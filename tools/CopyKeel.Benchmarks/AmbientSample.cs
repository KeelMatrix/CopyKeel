using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Infrastructure;

namespace CopyKeel.Benchmarks;

// Observe existing UI submissions. Never subscribe to CompositionTarget.Rendering:
// it would request continuous rendering even in the stopped control runs.
internal sealed class AmbientSample(AmbientOverlay art)
{
    private readonly List<double> costs = new(1024), intervals = new(1024), delays = new(2048);
    private long frames, previous, posted, peak;
    private int pending;
    private readonly AmbientDesign design = art.Design;
    private Window? playingWindow;
    private bool interrupted;
    private volatile bool done;

    public async Task<double> Measure(string workload, bool playing, int pair, int items,
        Func<Task> action, CopyTimings? timings = null)
    {
        using var process = Process.GetCurrentProcess();
        using var timer = new System.Threading.Timer(Probe);
        var dispatcher = art.Dispatcher;
        if (playing)
            playingWindow = Window.GetWindow(art) ?? throw new InvalidOperationException("No benchmark window.");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        dispatcher.Hooks.OperationCompleted += Observe;
        frames = art.FrameCount;
        long first = frames, workingSet = peak = Environment.WorkingSet;
        var cpu = process.TotalProcessorTime;
        var gen0 = GC.CollectionCount(0);
        var gen2 = GC.CollectionCount(2);
        var allocated = GC.GetTotalAllocatedBytes(true);
        var ui = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        timer.Change(20, 20);
        try { await action(); }
        finally
        {
            done = true;
            dispatcher.Hooks.OperationCompleted -= Observe;
        }
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var count = art.FrameCount - first;
        var uiBytes = GC.GetAllocatedBytesForCurrentThread() - ui;
        var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        var cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds;
        const double mib = 1 << 20;
        if (interrupted || playing != (count > 0) || (!playing && art.IsRunning))
            throw new InvalidOperationException($"Playback mismatch during {workload}: {count} frames.");
        AmbientBenchmark.Print(new
        {
            workload, playing, pair, seconds, items, perSecond = items / seconds,
            cpuSeconds, cpuPercent = 100 * cpuSeconds / seconds / Environment.ProcessorCount,
            allocatedMiB = bytes / mib, uiMiBPerSecond = uiBytes / mib / seconds,
            startMiB = workingSet / mib, peakMiB = Math.Max(peak, Environment.WorkingSet) / mib,
            gen0 = GC.CollectionCount(0) - gen0, gen2 = GC.CollectionCount(2) - gen2,
            frames = count, fps = count / seconds, submissionsMs = Stats(costs),
            frameGapMs = Stats(intervals), inputQueueMs = Stats(delays),
            workerSeconds = timings?.Snapshot().Where(x => x.Count > 0)
                .ToDictionary(x => x.Stage.ToString(), x => x.WorkerTime.TotalSeconds)
        });
        return seconds;
    }

    private void Observe(object? sender, DispatcherHookEventArgs e)
    {
        if (art.FrameCount == frames)
            return;
        frames = art.FrameCount;
        var now = Stopwatch.GetTimestamp();
        if (previous != 0)
            intervals.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
        previous = now;
        costs.Add(art.LastFrameMilliseconds);
    }

    private void Probe(object? state)
    {
        if (done || Interlocked.Exchange(ref pending, 1) != 0)
            return;
        peak = Math.Max(peak, Environment.WorkingSet);
        posted = Stopwatch.GetTimestamp();
        art.Dispatcher.BeginInvoke(DispatcherPriority.Input, Acknowledge);
    }

    private void Acknowledge()
    {
        if (!done)
        {
            delays.Add(Stopwatch.GetElapsedTime(posted).TotalMilliseconds);
            // A layout pass can legitimately stop the timer briefly. Reject
            // changes to the window or playback instead of timing a partial run.
            if (playingWindow is not null && (!art.IsVisible || playingWindow.WindowState == WindowState.Minimized ||
                art.Mode != AmbientPlayback.Playing || art.Design != design))
                interrupted = true;
        }
        Volatile.Write(ref pending, 0);
    }

    internal static object? Stats(List<double> values)
    {
        if (values.Count == 0)
            return null;
        values.Sort();
        var n = values.Count;
        return new
        {
            n, median = (values[(n - 1) / 2] + values[n / 2]) / 2,
            p95 = values[(int)Math.Ceiling(n * .95) - 1], max = values[^1]
        };
    }
}
