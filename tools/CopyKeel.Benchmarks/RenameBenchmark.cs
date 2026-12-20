using System.Diagnostics;
using System.IO;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Benchmarks;

internal static class RenameBenchmark
{
    private sealed record Measurement(double AnalyzeSeconds, double ExecuteSeconds, double TotalSeconds,
        long Written, long Verified, long Reused, long PeakSpace);

    public static void Run(string[] args)
    {
        var (files, mib, pairs) = args switch
        {
            [] => (8, 64, 3),
            [var count, var size, var repetitions] => (Number(count, 1, 1_000), Number(size, 1, 1_024),
                Number(repetitions, 1, 10)),
            _ => throw new ArgumentException("Use --moves [files MiB-per-file pairs].")
        };
        if ((long)files * mib > 8_192)
            throw new ArgumentException("Keep a disposable benchmark fixture at or below 8 GiB.");
        Console.WriteLine($"Physical rename benchmark: {files:N0} files × {mib:N0} MiB, {pairs} alternating pairs, SHA-256, 1 worker.");
        Console.WriteLine("Fixture creation and final checks are outside the measured time. Warm-cache effects vary by storage.");
        _ = Measure(2, 1, moving: false);
        _ = Measure(2, 1, moving: true);
        var copied = new List<Measurement>();
        var moved = new List<Measurement>();
        for (var pair = 0; pair < pairs; pair++)
        {
            if ((pair & 1) == 0)
            {
                copied.Add(Measure(files, mib, moving: false));
                moved.Add(Measure(files, mib, moving: true));
            }
            else
            {
                moved.Add(Measure(files, mib, moving: true));
                copied.Add(Measure(files, mib, moving: false));
            }
            Print($"Pair {pair + 1} ordinary", copied[^1]);
            Print($"Pair {pair + 1} moves", moved[^1]);
        }
        Console.WriteLine($"Median ordinary: execution {Median(copied.Select(run => run.ExecuteSeconds)):F2}s, " +
            $"overall {Median(copied.Select(run => run.TotalSeconds)):F2}s.");
        Console.WriteLine($"Median moves: analysis {Median(moved.Select(run => run.AnalyzeSeconds)):F2}s, " +
            $"execution {Median(moved.Select(run => run.ExecuteSeconds)):F2}s, overall {Median(moved.Select(run => run.TotalSeconds)):F2}s.");

        static int Number(string value, int min, int max) =>
            int.TryParse(value, out var number) && number >= min && number <= max
                ? number : throw new ArgumentException($"Benchmark argument must be between {min} and {max}.");

        static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        }

        static void Print(string label, Measurement run) => Console.WriteLine(
            $"{label}: analysis {run.AnalyzeSeconds:F2}s, execute {run.ExecuteSeconds:F2}s, total {run.TotalSeconds:F2}s; " +
            $"written {run.Written:N0} B, checked {run.Verified:N0} B, reused {run.Reused:N0} B, peak additional space {run.PeakSpace:N0} B");
    }

    private static Measurement Measure(int files, int mib, bool moving)
    {
        var root = Directory.CreateTempSubdirectory("CopyKeel-moves-benchmark-");
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root.FullName, "Original", "New")).FullName;
            var previous = Directory.CreateDirectory(Path.Combine(root.FullName, "Backup", "Old")).FullName;
            var payload = new byte[1 << 20];
            new Random(639).NextBytes(payload);
            var timestamp = DateTime.UtcNow.AddDays(-1);
            for (var index = 0; index < files; index++)
            {
                // Same-sized but distinct contents ensure every group is uniquely identifiable.
                BitConverter.TryWriteBytes(payload.AsSpan(), index);
                var file = Path.Combine(source, $"new-{index:D5}.bin");
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    for (var block = 0; block < mib; block++)
                        stream.Write(payload);
                    stream.Flush(flushToDisk: true);
                }
                File.SetLastWriteTimeUtc(file, timestamp);
                var old = Path.Combine(previous, $"old-{index:D5}.bin");
                File.Copy(file, old);
                File.SetAttributes(old, File.GetAttributes(file));
                File.SetLastWriteTimeUtc(old, timestamp);
            }

            var disk = new WindowsFileSystem();
            var original = disk.Identify(Path.Combine(root.FullName, "Original"));
            var backup = disk.Identify(Path.Combine(root.FullName, "Backup"));
            var state = new LocalState(Path.Combine(root.FullName, "State"));
            var control = new OperationControl(CancellationToken.None);
            var options = new CopyOptions { Verification = VerificationMode.Sha256, Retries = 0 };
            var watch = Stopwatch.StartNew();
            var session = new ComparisonService(disk).Compare(original, backup, new(), control, new());
            var details = disk.Details(backup);
            var analysis = 0d;
            var analysisBytes = 0L;
            SyncPlan plan;
            if (moving)
            {
                var time = watch.Elapsed.TotalSeconds;
                var tracker = new ProgressTracker();
                var candidates = new RenameBackups(disk).Analyze(session, control, tracker).Groups
                    .Select(group => group.Move).OfType<BackupMoveCandidate>().ToArray();
                analysis = watch.Elapsed.TotalSeconds - time;
                analysisBytes = tracker.Snapshot().VerifiedBytes;
                if (candidates.Length != files)
                    throw new IOException($"Expected {files} unique moves, found {candidates.Length}.");
                plan = PlanBuilder.BuildMoves(session, Guid.NewGuid(), options, candidates, details.AllocationUnit,
                    availableBytes: details.AvailableBytes);
            }
            else
                plan = PlanBuilder.Build(session, Guid.NewGuid(), options, details.AllocationUnit,
                    availableBytes: details.AvailableBytes);
            var engine = new CopyEngine(disk, state.Recovery);
            engine.CheckBeforeApproval(plan, control);
            var progress = new ProgressTracker(plan);
            var start = watch.Elapsed.TotalSeconds;
            var report = engine.Execute(plan.Approve(session), control, progress);
            var total = watch.Elapsed.TotalSeconds;
            var stats = progress.Snapshot();
            if (!report.Successful)
                throw new IOException(string.Join(Environment.NewLine, report.Issues.Select(issue => issue.Message)));
            var expected = checked((long)files * mib * (1 << 20));
            if (stats.CommittedFiles != files || stats.TransferredBytes != (moving ? 0 : expected))
                throw new IOException("Benchmark operation counts or data writes did not match the approved plan.");
            for (var index = 0; index < files; index++)
            {
                var newName = Path.Combine(backup.DisplayPath, "New", $"new-{index:D5}.bin");
                var oldName = Path.Combine(previous, $"old-{index:D5}.bin");
                if (new FileInfo(newName).Length != (long)mib << 20 || File.Exists(oldName) == moving)
                    throw new IOException("The final benchmark paths do not match the approved action.");
            }
            return new(analysis, total - start, total, stats.TransferredBytes, analysisBytes + stats.VerifiedBytes,
                plan.Summary.ReusedBytes, plan.Summary.Space.Peak);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
