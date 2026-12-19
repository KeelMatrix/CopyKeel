using CopyKeel.App;
using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed class CopyProgressDisplayTests
{
    private static readonly ProgressSnapshot Initial = new ProgressTracker().Snapshot();

    [Fact]
    public void Routine_steps_share_a_heading_and_control_states_show_immediately()
    {
        var display = new CopyProgressDisplay("Backing up files");
        foreach (var step in new[] { OperationPhase.Setup, OperationPhase.Copying, OperationPhase.Verifying,
                     OperationPhase.Flushing, OperationPhase.Committing, OperationPhase.Cleanup, OperationPhase.Finalizing })
            Assert.Equal("Backing up files", display.Update(Initial with { Phase = step, Path = $"{step}.txt" }).Heading);

        Assert.Equal(("Pause requested", "Waiting for a safe point to pause"),
            display.Update(Initial with { Phase = OperationPhase.PauseRequested }));
        Assert.Equal(("Paused", ""), display.Update(Initial with { Phase = OperationPhase.Paused }));
        Assert.Equal(("Cancelling", ""), display.Update(Initial with { Phase = OperationPhase.Cancelling }));
        Assert.Equal(("Needs attention", ""), display.Update(Initial with { Phase = OperationPhase.Error }));
        Assert.Equal(("Finished", ""), display.Update(Initial with { Phase = OperationPhase.Finished }));
        Assert.Equal(("Backing up files", "Waiting for storage or processing"), display.Update(Initial with { Stalled = true }));
    }

    [Fact]
    public void Estimate_waits_for_samples_and_ignores_an_isolated_spike()
    {
        var display = new CopyProgressDisplay("Backing up files");
        Assert.Equal("Estimating time remaining…", display.Update(Sample(0, 65, 90)).Timing);
        Assert.Equal("Estimating time remaining…", display.Update(Sample(1, 64, 89)).Timing);
        var first = display.Update(Sample(2, 63, 88)).Timing;
        Assert.StartsWith("About ", first, StringComparison.Ordinal);

        // The spike arrives at the next display update, so the window must filter it out.
        for (var second = 3; second < 7; second++)
            Assert.Equal(first, display.Update(Sample(second, 65 - second, 90 - second)).Timing);
        Assert.Equal("About 45s–1m 30s remaining", display.Update(Sample(7, 900, 1_500)).Timing);
    }

    [Fact]
    public void Moderate_changes_adjust_the_display_in_steps()
    {
        var display = new CopyProgressDisplay("Backing up files");
        display.Update(Sample(0, 100, 150));
        display.Update(Sample(1, 99, 149));
        Assert.Equal("About 1m 30s–2m 30s remaining", display.Update(Sample(2, 98, 148)).Timing);

        for (var second = 3; second < 7; second++)
            display.Update(Sample(second, 140 - second, 210 - second));
        Assert.Equal("About 1m 30s–3m 0s remaining", display.Update(Sample(7, 133, 203)).Timing);
    }

    [Fact]
    public void Sustained_slowdown_withdraws_the_old_estimate_before_showing_the_new_pace()
    {
        var display = new CopyProgressDisplay("Backing up files");
        for (var second = 0; second < 3; second++)
            display.Update(Sample(second, 65 - second, 90 - second));

        for (var second = 3; second < 7; second++)
            Assert.StartsWith("About ", display.Update(Sample(second, 360 - second, 480 - second)).Timing,
                StringComparison.Ordinal);
        Assert.Equal("Recalculating time remaining…", display.Update(Sample(7, 353, 473)).Timing);
        for (var second = 8; second < 12; second++)
            Assert.Equal("Recalculating time remaining…", display.Update(Sample(second, 360 - second, 480 - second)).Timing);
        Assert.Equal("About 5m 30s–8m 0s remaining", display.Update(Sample(12, 348, 468)).Timing);
    }

    [Fact]
    public void Missing_estimates_and_unmeasured_cleanup_do_not_reuse_a_stale_deadline()
    {
        var display = new CopyProgressDisplay("Copying");
        for (var i = 0; i < 4; i++)
            display.Update(Sample(i, 50, 90));
        Assert.Contains("About", display.Update(Sample(4, 45, 80)).Timing);
        Assert.DoesNotContain("About", display.Update(Sample(5, 45, 80) with { Eta = default }).Timing);
        Assert.DoesNotContain("About", display.Update(Sample(6, 45, 80)).Timing);
        var cleaning = Sample(7, 45, 80) with { RemovingDisplacedItems = true, RemovedItems = 84 };
        Assert.Contains("84", display.Update(cleaning).Timing);
        Assert.DoesNotContain("remaining", display.Update(cleaning).Timing);
        Assert.Contains("Waiting", display.Update(cleaning with { Stalled = true }).Timing);
        Assert.DoesNotContain("About", display.Update(Sample(15, 100, 190)).Timing);
    }

    private static ProgressSnapshot Sample(int elapsed, int minimum, int maximum) => Initial with
    {
        Phase = OperationPhase.Copying,
        ActiveElapsed = TimeSpan.FromSeconds(elapsed),
        Eta = new(TimeSpan.FromSeconds(minimum), TimeSpan.FromSeconds(maximum), EtaConfidence.Medium)
    };
}
