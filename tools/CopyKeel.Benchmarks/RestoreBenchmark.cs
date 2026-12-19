using System.Diagnostics;
using System.IO;
using CopyKeel.Core;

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
            _ => throw new ArgumentException("Unknown restore case. Use --help.")
        };
        var options = new Options(files, shape, missing == 0 ? 0 : 50, false, 0, 0,
            false, "mixed", VerificationMode.Sha256, false, 1) { MissingFiles = missing };
        Console.WriteLine($"restore {args[0]}, simulated, {files:N0} files");
        var tree = args[0] == "tree";
        var disk = new RestoreListings(options, tree);
        var folders = tree ? 1 + (files + Shape.MixedBatch - 1) / Shape.MixedBatch : 0;
        Program.RunWithDispatcher(() => Measure(options, disk, SyntheticData.Original, SyntheticData.Backup, folders));
    }

    private static void Measure(Options options, IScanFileSystem disk, Endpoint source, Endpoint target, int folders)
    {
        var missing = options.MissingFiles!.Value;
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

        watch.Restart();
        var plan = PlanBuilder.Build(session, Guid.Empty, new(), 4096);
        var planning = watch.Elapsed.TotalMilliseconds;
        if (session.Selection != selected || plan.Summary.Files != missing || plan.Summary.Directories != folders ||
            plan.Summary.Replacements != 0 || plan.Options.Verification != VerificationMode.Sha256)
            throw new IOException("Restore plan does not match missing items.");
        foreach (var operation in plan.Operations)
        {
            if (operation.Type == OperationType.CreateDirectory)
                continue;
            var index = int.Parse(RelativePath.Name(operation.RelativePath).AsSpan(5, 8));
            if (!Shape.BackupMissing(index, options))
                throw new IOException($"Unexpected plan item {operation.RelativePath}.");
        }
        Console.WriteLine($"plan {planning:N1} ms, {missing:N0} files, {folders:N0} folders, 0 replacements");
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
