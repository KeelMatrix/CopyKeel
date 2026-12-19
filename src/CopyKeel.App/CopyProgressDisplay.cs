using CopyKeel.Core;

namespace CopyKeel.App;

internal sealed class CopyProgressDisplay(string operation)
{
    private const int SampleCount = 5;
    private const double PublishInterval = 5;
    private readonly (double Earliest, double Latest)[] samples = new (double, double)[SampleCount];
    private int nextSample;
    private int sampleCount;
    private double sampledAt = double.NegativeInfinity;
    private double publishedAt = double.NegativeInfinity;
    private (double Earliest, double Latest)? displayedFinish;
    private string estimate = "Estimating time remaining…";

    public (string Heading, string Timing) Update(ProgressSnapshot snapshot)
    {
        if (snapshot.Stalled || snapshot.RemovingDisplacedItems || snapshot.Eta.Minimum is null || snapshot.Eta.Maximum is null)
        {
            sampleCount = nextSample = 0;
            sampledAt = publishedAt = double.NegativeInfinity;
            displayedFinish = null;
            estimate = "Estimating time remaining…";
        }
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

    private string Estimate(double now, EtaRange range)
    {
        if (now - sampledAt < 1 || range.Minimum is not { } minimum || range.Maximum is not { } maximum)
            return estimate;

        // Filter projected finish times. A steady deadline then counts down with active time.
        samples[nextSample] = (now + minimum.TotalSeconds, now + maximum.TotalSeconds);
        nextSample = (nextSample + 1) % samples.Length;
        sampleCount = Math.Min(sampleCount + 1, samples.Length);
        sampledAt = now;
        if (sampleCount < 3 || now - publishedAt < PublishInterval)
            return estimate;

        Span<double> earliest = stackalloc double[sampleCount];
        Span<double> latest = stackalloc double[sampleCount];
        for (var index = 0; index < sampleCount; index++)
            (earliest[index], latest[index]) = samples[index];
        earliest.Sort();
        latest.Sort();
        var middle = sampleCount / 2;
        var proposed = (Earliest: earliest[middle], Latest: latest[middle]);
        publishedAt = now;

        if (displayedFinish is { } previous)
        {
            var remaining = Math.Max(0, previous.Latest - now);
            var proposedRemaining = Math.Max(0, proposed.Latest - now);
            var shorter = Math.Min(remaining, proposedRemaining);
            var longer = Math.Max(remaining, proposedRemaining);
            if (longer - shorter > Math.Max(30, shorter))
            {
                // Several observations indicate a different pace. Withdraw the old estimate until the next update.
                displayedFinish = null;
                return estimate = "Recalculating time remaining…";
            }

            var maxCorrection = Math.Max(5, remaining * 0.15);
            proposed = (Smooth(previous.Earliest, proposed.Earliest, maxCorrection),
                Smooth(previous.Latest, proposed.Latest, maxCorrection));
        }

        displayedFinish = proposed;
        return estimate = Format(Math.Max(0, proposed.Earliest - now), Math.Max(0, proposed.Latest - now));
    }

    private static double Smooth(double previous, double proposed, double maxCorrection) =>
        previous + Math.Clamp((proposed - previous) * 0.35, -maxCorrection, maxCorrection);

    private static string Format(double from, double to)
    {
        if (to <= 30)
            return "Less than 30s remaining";
        var step = to >= 1_800 ? 300 : to >= 600 ? 60 : to >= 120 ? 30 : 15;
        var lower = TimeSpan.FromSeconds(Math.Floor(from / step) * step);
        var upper = TimeSpan.FromSeconds(Math.Ceiling(to / step) * step);
        return lower == TimeSpan.Zero
            ? $"About {Text.Time(upper)} or less remaining"
            : $"About {Text.Time(lower)}–{Text.Time(upper)} remaining";
    }
}
