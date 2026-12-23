using CopyKeel.Core;

namespace CopyKeel.App;

internal sealed class CopyProgressDisplay(string operation)
{
    private const int SampleCount = 5;
    private const double PublishInterval = 5;
    private const double StaleAfter = 2 * PublishInterval;
    private const string WarmingUp = "Estimating time remaining…";
    private readonly double[] deadlines = new double[SampleCount];
    private int nextSample;
    private int sampleCount;
    private double sampledAt = double.NegativeInfinity;
    private double publishedAt = double.NegativeInfinity;
    private double? displayedFinish;
    private double roundedSeconds;
    private string estimate = WarmingUp;

    public (string Heading, string Timing) Update(ProgressSnapshot snapshot)
    {
        if (snapshot.RemovingDisplacedItems || snapshot.Stalled && snapshot.SinceActivity.TotalSeconds >= StaleAfter ||
            snapshot.Phase is OperationPhase.Finished or OperationPhase.Error or OperationPhase.Cancelling)
            Reset();
        var timing = snapshot.Phase switch
        {
            OperationPhase.PauseRequested => "Waiting for a safe point to pause",
            OperationPhase.Paused or OperationPhase.Cancelling or OperationPhase.Finished or OperationPhase.Error => "",
            _ when snapshot.Stalled => "Waiting for storage or processing",
            _ when snapshot.RemovingDisplacedItems => $"Removing old items · {snapshot.RemovedItems:N0} removed",
            _ => Estimate(snapshot.ActiveElapsed.TotalSeconds, snapshot.Eta)
        };
        return (Heading(snapshot.Phase, operation), timing);
    }

    public static string Heading(OperationPhase phase, string? operation = null) => phase switch
    {
        OperationPhase.PauseRequested => "Pause requested",
        OperationPhase.Paused => "Paused",
        OperationPhase.Cancelling => "Cancelling",
        OperationPhase.Finished => "Finished",
        OperationPhase.Error => "Needs attention",
        _ => operation ?? Text.Label(phase)
    };

    private void Reset()
    {
        sampleCount = nextSample = 0;
        sampledAt = publishedAt = double.NegativeInfinity;
        displayedFinish = null;
        roundedSeconds = 0;
        estimate = WarmingUp;
    }

    private string Estimate(double now, EtaRange range)
    {
        // Bridge a brief gap in observations, but don't extrapolate an old deadline indefinitely.
        if (range.Expected is not { } expected)
        {
            if (sampleCount > 0 && now - sampledAt >= StaleAfter)
                Reset();
            return estimate;
        }
        if (now - sampledAt < 1)
            return estimate;

        // Median finish time rejects isolated spikes without lagging a steady countdown.
        deadlines[nextSample] = now + expected.TotalSeconds;
        nextSample = (nextSample + 1) % SampleCount;
        sampleCount = Math.Min(sampleCount + 1, SampleCount);
        sampledAt = now;
        var warmup = range.Confidence == EtaConfidence.Low ? SampleCount : 3;
        if (sampleCount < warmup || now - publishedAt < PublishInterval)
            return estimate;

        Span<double> ordered = stackalloc double[sampleCount];
        deadlines.AsSpan(0, sampleCount).CopyTo(ordered);
        ordered.Sort();
        var proposed = Math.Max(0, ordered[sampleCount / 2] - now);
        publishedAt = now;

        if (displayedFinish is { } previous)
        {
            var remaining = Math.Max(0, previous - now);
            var change = proposed - remaining;
            // Let sustained shifts correct faster than small fluctuations. Limit the size
            // of a single visible revision in either direction, even after a cache cliff.
            var weight = Math.Abs(change) > remaining * 0.15 ? 0.65 : 0.3;
            var decrease = Math.Max(15, remaining * 0.30);
            var increase = Math.Max(20, remaining * 0.40);
            proposed = remaining + Math.Clamp(change * weight, -decrease, increase);
        }

        displayedFinish = now + proposed;
        return estimate = Format(proposed);
    }

    private string Format(double seconds)
    {
        if (seconds < 10)
        {
            roundedSeconds = 0;
            return "Less than 10s remaining";
        }
        var step = seconds switch
        {
            >= 86_400 => 3600,
            >= 21_600 => 900,
            >= 3600 => 300,
            >= 600 => 60,
            >= 120 => 15,
            _ => 5
        };
        // A small dead band keeps a noisy forecast from bouncing across a rounding boundary.
        if (Math.Abs(seconds - roundedSeconds) < step * 0.65)
            return estimate;
        roundedSeconds = Math.Round(seconds / step) * step;
        var duration = TimeSpan.FromSeconds(roundedSeconds);
        var label = duration switch
        {
            { TotalHours: >= 1, Minutes: 0 } => $"{(int)duration.TotalHours}h",
            { TotalHours: < 1, Minutes: > 0, Seconds: 0 } => $"{duration.Minutes}m",
            _ => Text.Time(duration)
        };
        return $"About {label} remaining";
    }
}
