using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Benchmarks;

internal static class RestoreBenchmark
{
    public static void Run(string[] args)
    {
        // A fresh process per case keeps peak working sets independent.
        var (files, missing, shape) = args switch
        {
            ["present"] => (1_000_000, 0, "mixed"),
            ["few"] => (1_000_000, 10_000, "mixed"),
            ["photos"] => (1_000_000, 37, "mixed"),
            ["tree"] => (100_000, 100_000, "mixed"),
            ["wide"] => (500_000, 500, "wide"),
            ["deep"] => (90_000, 90, "deep"),
            ["photos", "--real", "--copy"] => (10_000, 37, "mixed"),
            ["mixed", "--real", "--copy"] => (512, 512, "mixed"),
            _ => throw new ArgumentException("Unknown restore case. Use --help.")
        };
        var physical = args.Contains("--real");
        var large = args[0] == "mixed";
        var options = new Options(files, shape, missing == 0 ? 0 : 50, physical, large ? 256 : 8, large ? 64 : 0,
            physical, "mixed", VerificationMode.Sha256, false, 1) { MissingFiles = missing };
        Console.WriteLine($"restore {args[0]}, {(physical ? "physical" : "simulated")}, {files:N0} files" +
            (large ? " plus one 64 MiB file" : ""));
        if (physical)
        {
            using var data = PhysicalData.Create(options);
            var disk = new WindowsFileSystem(data.State.Recovery);
            Program.RunWithDispatcher(() => Measure(options, disk, data.Original, data.Backup, 0, data.State));
            VerifyFixture(options, data);
        }
        else
        {
            var tree = args[0] == "tree";
            var disk = new RestoreListings(options, tree);
            var folders = tree ? 1 + (files + Shape.MixedBatch - 1) / Shape.MixedBatch : 0;
            Program.RunWithDispatcher(() => Measure(options, disk, SyntheticData.Original, SyntheticData.Backup, folders, null));
        }
    }

    // Check final contents and write times independently of CopyEngine's counters.
    // Keep these extra reads outside both the timings and the dispatcher probe.
    private static void VerifyFixture(Options options, PhysicalData data)
    {
        var payload = PhysicalData.Payload(options);
        for (var i = 0; i < options.Count; i++)
        {
            var path = Path.Combine(Shape.Folder(i, options), Shape.Name(i));
            var size = payload.Length * (i % 8) / 7;
            Check(data.Original, path, size, data.Reference);
            var edited = !Shape.BackupMissing(i, options) && Shape.BackupOlder(i, options.Changed);
            Check(data.Backup, path, edited ? size / 2 : size, edited ? data.Reference.AddDays(-2) : data.Reference);
        }
        if (options.LargeMiB > 0)
        {
            using var source = File.OpenRead(Path.Combine(data.Original.DisplayPath, "large.bin"));
            using var target = File.OpenRead(Path.Combine(data.Backup.DisplayPath, "large.bin"));
            if (source.Length != (long)options.LargeMiB << 20 ||
                File.GetLastWriteTimeUtc(source.Name) != File.GetLastWriteTimeUtc(target.Name) ||
                !SHA256.HashData(source).AsSpan().SequenceEqual(SHA256.HashData(target)))
                throw new IOException("Restored large file differs from the backup.");
        }
        Console.WriteLine("File contents and modification times checked on both sides.");

        void Check(Endpoint root, string relative, int size, DateTime expected)
        {
            var path = Path.Combine(root.DisplayPath, relative);
            if (File.GetLastWriteTimeUtc(path) != expected || !payload.AsSpan(0, size).SequenceEqual(File.ReadAllBytes(path)))
                throw new IOException($"Unexpected contents or modification time in {path}.");
        }
    }

    private static void Measure(Options options, IScanFileSystem disk, Endpoint source, Endpoint target,
        int folders, LocalState? state)
    {
        var missing = options.MissingFiles!.Value + (options.LargeMiB > 0 ? 1 : 0);
        var locations = state is null ? null : new RestoreLocations(state, []);
        locations?.Validate(source, target);
        var control = new OperationControl(CancellationToken.None);
        var progress = new ProgressTracker();
        var allocated = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        var session = new ComparisonService(disk).CompareRestore(source, target, RestoreMode.MissingOnly, null, control, progress);
        var duration = watch.Elapsed.TotalSeconds;
        var compared = progress.Snapshot().Compared;
        Console.WriteLine($"discovery {duration:N3} s, {compared:N0} entries, {compared / duration:N0}/s");

        watch.Restart();
        var ids = new ResultQuery("", ComparisonStatus.New, true, ResultField.Name, false).Build(session, new HashSet<int>());
        var filter = watch.Elapsed.TotalMilliseconds;
        var selected = session.Selection;
        if (ids.Length != missing || selected.Files != missing || selected.Directories != folders ||
            session.Get(0).Scan != ScanState.Complete)
            throw new IOException($"Incorrect discovery. Found {selected.Files} files and {selected.Directories} folders.");

        watch.Restart();
        session.SelectAll(session.Traverse(), false);
        var clear = watch.Elapsed.TotalMilliseconds;
        if (session.SelectedCount != 0)
            throw new IOException("Clearing checks failed.");
        watch.Restart();
        session.SelectAll(session.Traverse(), true);
        var check = watch.Elapsed.TotalMilliseconds;
        var toggleCount = Math.Min(100, ids.Length);
        watch.Restart();
        for (var i = 0; i < toggleCount; i++)
        {
            session.Select([ids[i]], false);
            session.Select([ids[i]], true);
        }
        var toggles = watch.Elapsed.TotalMilliseconds;
        Console.WriteLine($"missing filter {filter:N1} ms, clear {clear:N1} ms, check {check:N1} ms, " +
            $"{toggleCount} individual toggle pairs {toggles:N2} ms");

        var details = (disk as WindowsFileSystem)?.Details(target);
        watch.Restart();
        var plan = PlanBuilder.Build(session, Guid.Empty, new(), details?.AllocationUnit ?? 4096, availableBytes: details?.AvailableBytes);
        var planning = watch.Elapsed.TotalMilliseconds;
        if (session.Selection != selected || plan.Summary.Files != missing || plan.Summary.Directories != folders ||
            plan.Summary.Replacements != 0 || plan.Options.Verification != VerificationMode.Sha256)
            throw new IOException("Restore plan does not match missing items.");
        foreach (var operation in plan.Operations)
        {
            if (operation.Type == OperationType.CreateDirectory || operation.RelativePath == "large.bin")
                continue;
            var index = int.Parse(RelativePath.Name(operation.RelativePath).AsSpan(5, 8));
            if (!Shape.BackupMissing(index, options))
                throw new IOException($"Unexpected plan item {operation.RelativePath}.");
        }
        Console.WriteLine($"plan {planning:N1} ms, {missing:N0} files, {folders:N0} folders, 0 replacements");
        if (state is not null && disk is WindowsFileSystem windows)
        {
            var tracker = new ProgressTracker(plan, control: control);
            var timings = new CopyTimings();
            var engine = new CopyEngine(windows, state.Recovery, timings, restoration: locations);
            var approved = plan.ApproveRestore(session);
            watch.Restart();
            var report = engine.Execute(approved, control, tracker);
            var seconds = watch.Elapsed.TotalSeconds;
            var final = tracker.Snapshot();
            if (!report.Successful || final.CommittedFiles != missing || final.CommittedBytes != selected.Bytes)
                throw new IOException("Incomplete restore. " + string.Join("\n", report.Issues.Take(3).Select(issue => issue.Message)));
            Console.WriteLine($"SHA-256 restore {seconds:N3} s wall, {final.CommittedBytes:N0} bytes, " +
                $"{final.CommittedBytes / 1_048_576d / seconds:N2} MiB/s, {missing / seconds:N1} files/s");
            foreach (var sample in timings.Snapshot().Where(sample => sample.Count > 0))
                Console.WriteLine($"  {sample.Stage,-17} {sample.WorkerTime.TotalMilliseconds,9:N1} worker ms");
        }
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"allocations {(GC.GetTotalAllocatedBytes() - allocated) / 1_048_576d:N1} MiB, " +
            $"peak working set {process.PeakWorkingSet64 / 1_048_576d:N1} MiB");
    }

    // Supply stable IDs and constant-time probes for restore plan validation. The tree
    // case places the whole generated collection inside one missing directory.
    private sealed class RestoreListings(Options options, bool tree) : IScanFileSystem
    {
        private readonly SyntheticData listings = new(options);
        private static readonly FileStamp DirectoryStamp = new(0, 1, FileAttributes.Directory);

        public DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken)
        {
            if (tree && relative.Length == 0)
                return new(root == SyntheticData.Original ? [new("collection", DirectoryStamp)] : [], false, new(root.RootId, 1));
            var path = tree ? relative["collection".Length..].TrimStart('\\') : relative;
            var list = listings.List(root, path, cancellationToken);
            var id = path.Length == 0 ? tree ? 3UL : root.RootId :
                options.Shape == "deep" ? (ulong)path.Length + 4 : ulong.Parse(path.AsSpan(7)) + 4;
            return list with { Identity = new(id, 1) };
        }

        public PathObservation? Probe(Endpoint root, string relative, OperationControl control)
        {
            control.Checkpoint();
            var index = int.Parse(RelativePath.Name(relative).AsSpan(5, 8));
            if (root == SyntheticData.Backup && Shape.BackupMissing(index, options))
                return null;
            return new PathObservation(ReadStamp(root, relative), new((ulong)options.Count + (ulong)index + 10, 1)) { Changed = 1 };
        }

        public FileStamp ReadStamp(Endpoint root, string relative) => listings.ReadStamp(root, relative);

        public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null) =>
            throw new IOException("Missing-only discovery attempted to hash contents.");
    }
}
