using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Benchmarks;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Contains("--help"))
        {
            Console.WriteLine("CopyKeel benchmark\n--count N --shape mixed|deep|wide --changed N --real --payload-kib N --large-mib N --copy");
            Console.WriteLine("--copy-kind mixed|new|replace|verified --verification basic|size|sha256 --versions --workers N");
            Console.WriteLine("--ambient render | compare [--passes N] | copy --real --copy [--count N]  [--pairs N]");
            Console.WriteLine("--restore present|few|photos|tree|wide|deep   or   --restore photos|mixed --real --copy");
            Console.WriteLine("--moves [files MiB-per-file pairs]  (isolated physical rename comparison)");
            return 0;
        }

        try
        {
            if (args is ["--ambient", ..])
                return AmbientBenchmark.Run(args[1..]);
            if (args is ["--moves", ..])
            {
                RenameBenchmark.Run(args[1..]);
                return 0;
            }
            if (args is ["--restore", ..])
            {
                RestoreBenchmark.Run(args[1..]);
                return 0;
            }
            var options = Options.Parse(args);
            if (options.Real)
            {
                using var dataset = PhysicalData.Create(options);
                RunWithDispatcher(() => Measure(options, dataset.FileSystem, dataset.Original, dataset.Backup, dataset.State));
            }
            else
            {
                var synthetic = new SyntheticData(options);
                RunWithDispatcher(() => Measure(options, synthetic, SyntheticData.Original, SyntheticData.Backup, null));
            }
            return 0;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(failure.Message);
            return 1;
        }
    }

    internal static void RunWithDispatcher(Action measure)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var display = new DispatcherFrame();
        var jitter = new List<double>();
        var last = Stopwatch.GetTimestamp();
        var timer = new DispatcherTimer(DispatcherPriority.Input, dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            jitter.Add(Stopwatch.GetElapsedTime(last).TotalMilliseconds);
            last = Stopwatch.GetTimestamp();
        };
        timer.Start();
        var workload = Task.Run(measure);
        _ = workload.ContinueWith(_ => dispatcher.BeginInvoke(() => display.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(display);
        timer.Stop();
        workload.GetAwaiter().GetResult();
        jitter.Sort();
        if (jitter.Count > 0)
            Console.WriteLine($"dispatcher 16 ms heartbeat: {jitter.Count:N0} ticks, p95 {jitter[(int)((jitter.Count - 1) * 0.95)]:N1} ms, max {jitter[^1]:N1} ms");
    }

    private static void Measure(Options options, IScanFileSystem disk, Endpoint original, Endpoint backup, LocalState? state)
    {
        var watch = Stopwatch.StartNew();
        var allocated = GC.GetTotalAllocatedBytes();
        var control = new OperationControl(CancellationToken.None);
        var first = TimeSpan.Zero;
        Console.WriteLine($"{(state is null ? "simulated" : "physical")} {options.Shape}, {options.Count:N0} original entries, {options.Changed}% changed");
        var progress = new ProgressTracker();
        var scanner = new ComparisonService(disk);
        var comparison = new ComparisonOptions
        {
            Depth = null, Mode = options.CopyKind == "verified" ? ComparisonMode.Strict : ComparisonMode.Fast
        };
        var session = scanner.Compare(original, backup, comparison, control, progress, preview =>
        {
            _ = preview.Children(0).Take(50).Select(id => (preview.Get(id), preview.GetPath(id))).ToArray();
            first = watch.Elapsed;
        });
        var compare = watch.Elapsed;
        var progressSnapshot = progress.Snapshot();
        Console.WriteLine($"compare: {progressSnapshot.Compared:N0} entries in {compare.TotalSeconds:N2} s " +
            $"({progressSnapshot.Compared / Math.Max(compare.TotalSeconds, 0.0001):N0}/s), first page sample {first.TotalMilliseconds:N1} ms");
        Console.WriteLine($"enumerated metadata: {progressSnapshot.Discovered:N0} entries across both sides");

        var query = new ResultQuery("file", ComparisonStatus.Modified, true, ResultField.OriginalSize, true);
        watch.Restart();
        var index = query.Build(session, new HashSet<int>());
        var filter = watch.Elapsed;
        watch.Restart();
        var page = index.Take(500).Select(id => (session.Get(id), session.GetPath(id))).ToArray();
        var pageMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        session.SelectAll(index, null);
        Console.WriteLine($"filter + size sort {index.LongLength:N0} rows: {filter.TotalMilliseconds:N1} ms, project {page.Length} rows: {pageMs:N1} ms, " +
            $"bulk invert: {watch.Elapsed.TotalMilliseconds:N1} ms");
        session.SelectAll(index, null);

        using (var cancellation = new CancellationTokenSource())
        {
            long cancelledAt = 0;
            try
            {
                scanner.Compare(original, backup, comparison, new(cancellation.Token), new(), _ =>
                {
                    cancelledAt = Stopwatch.GetTimestamp();
                    cancellation.Cancel();
                });
            }
            catch (OperationCanceledException) when (cancelledAt != 0)
            {
                Console.WriteLine($"comparison cancellation at first results: {Stopwatch.GetElapsedTime(cancelledAt).TotalMilliseconds:N1} ms");
            }
        }

        if (state is not null && disk is WindowsFileSystem windows)
        {
            var file = default(ComparisonEntry);
            var maximum = -1L;
            foreach (var id in session.Traverse())
            {
                var candidate = session.Get(id);
                if (candidate.Original is { IsDirectory: false } stamp && stamp.Size > maximum)
                {
                    maximum = stamp.Size;
                    file = candidate;
                }
            }
            if (maximum >= 0)
            {
                watch.Restart();
                _ = windows.Hash(original, session.GetPath(file.Id), file.Original!.Value, control);
                Console.WriteLine($"SHA-256: {maximum:N0} bytes in {watch.Elapsed.TotalMilliseconds:N1} ms");
            }
            if (options.Copy)
            {
                var plan = PlanBuilder.Build(session, Guid.NewGuid(), new()
                {
                    Verification = options.Verification, PreserveVersions = options.Versions, Workers = options.Workers
                }, windows.Details(backup).AllocationUnit);
                if (options.CopyKind == "verified" && (plan.Summary.Replacements == 0 ||
                    plan.Summary.Replacements != session.Traverse().Count(id =>
                        session.Get(id).Result.Verification == VerificationState.Sha256Different)))
                    throw new IOException("The fixture did not produce the requested verified replacements.");
                var tracker = new ProgressTracker(plan, control: control);
                var timings = new CopyTimings();
                Console.WriteLine($"copy configuration: {options.CopyKind}, {options.Verification}, versions {options.Versions}, {options.Workers} workers");
                var forecasts = new List<(double Elapsed, double Lower, double Upper)>();
                using var sampling = new CancellationTokenSource();
                var sampler = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                    try
                    {
                        while (await timer.WaitForNextTickAsync(sampling.Token))
                        {
                            var snapshot = tracker.Snapshot();
                            if (snapshot.Eta is { Minimum: { } lower, Maximum: { } upper })
                                forecasts.Add((snapshot.ActiveElapsed.TotalSeconds, lower.TotalSeconds, upper.TotalSeconds));
                        }
                    }
                    catch (OperationCanceledException) when (sampling.IsCancellationRequested) { }
                });
                watch.Restart();
                RunReport result;
                TimeSpan copy;
                try
                {
                    result = new CopyEngine(windows, state.Recovery, timings).Execute(plan.Approve(session), control, tracker);
                    copy = watch.Elapsed;
                }
                finally
                {
                    sampling.Cancel();
                    sampler.GetAwaiter().GetResult();
                }
                var final = tracker.Snapshot();
                Console.WriteLine($"copy + durable staging: {final.CommittedFiles:N0} files, {final.CommittedBytes:N0} bytes in " +
                    $"{copy.TotalSeconds:N2} s ({final.CommittedFiles / Math.Max(copy.TotalSeconds, 0.0001):N0} files/s, " +
                    $"{final.CommittedBytes / Math.Max(copy.TotalSeconds, 0.0001) / 1_048_576:N2} MiB/s), errors {final.Failed:N0}");
                var errors = forecasts
                    .Where(sample => final.ActiveElapsed.TotalSeconds - sample.Elapsed >= 1)
                    .Select(sample => (Actual: final.ActiveElapsed.TotalSeconds - sample.Elapsed, sample.Lower, sample.Upper))
                    .ToArray();
                if (errors.Length > 0)
                {
                    var relativeErrors = errors.Select(sample =>
                        Math.Abs((sample.Lower + sample.Upper) / 2 - sample.Actual) / sample.Actual).Order().ToArray();
                    Console.WriteLine($"ETA measured copy: {errors.Length:N0} observations, median midpoint error {relativeErrors[errors.Length / 2]:P1}, " +
                        $"range coverage {(double)errors.Count(sample => sample.Actual >= sample.Lower && sample.Actual <= sample.Upper) / errors.Length:P1}");
                }
                foreach (var sample in timings.Snapshot().Where(sample => sample.Count > 0))
                    Console.WriteLine($"  {sample.Stage,-17} {sample.Count,7:N0} calls {sample.WorkerTime.TotalMilliseconds,9:N1} worker ms");
                if (!result.Successful)
                    throw new IOException(string.Join("\n", result.Issues.Take(3).Select(issue => issue.Message)));
            }
        }

        watch.Restart();
        var trackerOverhead = new ProgressTracker();
        for (var indexer = 0; indexer < 1_000_000; indexer++)
            trackerOverhead.AddVerified(4096);
        var progressMs = watch.Elapsed.TotalMilliseconds;
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"progress: 1M counter updates in {progressMs:N1} ms; allocations {(GC.GetTotalAllocatedBytes() - allocated) / 1_048_576d:N1} MiB; " +
            $"process peak working set {process.PeakWorkingSet64 / 1_048_576d:N1} MiB");
        EtaScenario.Run(SyntheticData.Original, SyntheticData.Backup);
    }
}
