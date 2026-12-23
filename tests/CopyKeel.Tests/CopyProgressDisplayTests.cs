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
        Assert.Equal("About 1m 10s remaining", display.Update(Sample(7, 900, 1_500)).Timing);
    }

    [Fact]
    public void Moderate_changes_adjust_the_display_in_steps()
    {
        var display = new CopyProgressDisplay("Backing up files");
        display.Update(Sample(0, 100, 150));
        display.Update(Sample(1, 99, 149));
        Assert.Equal("About 2m remaining", display.Update(Sample(2, 98, 148)).Timing);

        for (var second = 3; second < 7; second++)
            display.Update(Sample(second, 140 - second, 210 - second));
        Assert.Equal("About 2m 30s remaining", display.Update(Sample(7, 133, 203)).Timing);
    }

    [Fact]
    public void Sustained_slowdown_corrects_in_steps_without_losing_the_estimate()
    {
        var display = new CopyProgressDisplay("Backing up files");
        for (var second = 0; second < 3; second++)
            display.Update(Sample(second, 65 - second, 90 - second));

        for (var second = 3; second < 7; second++)
            Assert.StartsWith("About ", display.Update(Sample(second, 360 - second, 480 - second)).Timing,
                StringComparison.Ordinal);
        var revised = display.Update(Sample(7, 353, 473)).Timing;
        Assert.Equal("About 1m 40s remaining", revised);
        for (var second = 8; second < 12; second++)
            Assert.Equal(revised, display.Update(Sample(second, 360 - second, 480 - second)).Timing);
        var last = "";
        for (var second = 12; second <= 62; second++)
        {
            last = display.Update(Sample(second, 360 - second, 480 - second)).Timing;
            Assert.StartsWith("About ", last, StringComparison.Ordinal);
        }
        Assert.Equal("About 6m remaining", last);
    }

    [Fact]
    public void Brief_gaps_preserve_the_estimate_but_unmeasured_cleanup_discards_the_old_deadline()
    {
        var display = new CopyProgressDisplay("Copying");
        for (var i = 0; i < 4; i++)
            display.Update(Sample(i, 50, 90));
        var first = display.Update(Sample(4, 45, 80)).Timing;
        Assert.Contains("About", first);
        Assert.Equal(first, display.Update(Sample(5, 45, 80) with { Eta = default }).Timing);
        Assert.Equal(first, display.Update(Sample(6, 45, 80)).Timing);
        var cleaning = Sample(7, 45, 80) with { RemovingDisplacedItems = true, RemovedItems = 84 };
        Assert.Contains("84", display.Update(cleaning).Timing);
        Assert.DoesNotContain("remaining", display.Update(cleaning).Timing);
        Assert.Contains("Waiting", display.Update(cleaning with { Stalled = true }).Timing);
        Assert.DoesNotContain("About", display.Update(Sample(15, 100, 190)).Timing);
    }

    [Theory]
    [InlineData(1200, 7200, "About 1h 10m remaining")]
    [InlineData(3600, 43200, "About 6h 30m remaining")]
    [InlineData(1800, 14400, "About 2h 15m remaining")]
    [InlineData(120, 2400, "About 21m remaining")]
    [InlineData(300, 3300, "About 30m remaining")]
    [InlineData(10, 40, "About 25s remaining")]
    [InlineData(4, 12, "Less than 10s remaining")]
    public void Reports_one_rounded_estimate_even_with_high_uncertainty(int lower, int upper, string expected)
    {
        var display = new CopyProgressDisplay("Restoring files");
        for (var second = 0; second < 2; second++)
            display.Update(Sample(second, lower - second, upper - second));
        Assert.Equal(expected, display.Update(Sample(2, lower - 2, upper - 2)).Timing);
    }

    [Fact]
    public void Large_speedup_stays_visible_and_converges_without_jumping_from_hours_to_minutes()
    {
        var display = new CopyProgressDisplay("Moving verified backup files");
        for (var second = 0; second < 3; second++)
            display.Update(Sample(second, 10800 - second, 36000 - second));
        var last = "";
        for (var second = 3; second <= 72; second++)
        {
            var text = display.Update(Sample(second, 300 - second, 3600 - second)).Timing;
            Assert.StartsWith("About ", text, StringComparison.Ordinal);
            Assert.DoesNotContain("–", text);
            if (second == 7) Assert.Equal("About 4h 35m remaining", text);
            if (second > 3 && second % 5 != 2) Assert.Equal(last, text);
            last = text;
        }
        Assert.Equal("About 32m remaining", last);
    }

    [Fact]
    public void A_change_in_uncertainty_alone_does_not_reprice_a_steady_deadline()
    {
        var display = new CopyProgressDisplay("Transferring saved version");
        for (var second = 0; second <= 17; second++)
        {
            var width = second < 4 ? 1700 : 120;
            var text = display.Update(Sample(second, 1800 - second - width, 1800 - second + width)).Timing;
            if (second >= 2) Assert.Equal("About 30m remaining", text);
        }
    }

    [Fact]
    public void Pause_freezes_the_countdown_and_a_long_storage_wait_invalidates_the_old_forecast()
    {
        var display = new CopyProgressDisplay("Backing up files");
        for (var second = 0; second < 3; second++)
            display.Update(Sample(second, 90 - second, 110 - second));
        Assert.Empty(display.Update(Sample(2, 88, 108) with
        {
            Phase = OperationPhase.Paused, WallElapsed = TimeSpan.FromHours(1)
        }).Timing);
        Assert.Equal("About 1m 40s remaining", display.Update(Sample(3, 87, 107)).Timing);
        Assert.Contains("Waiting", display.Update(Sample(25, 70, 90) with
        {
            Stalled = true, SinceActivity = TimeSpan.FromSeconds(22)
        }).Timing);
        Assert.DoesNotContain("About", display.Update(Sample(26, 500, 700)).Timing);
    }

    [Fact]
    public void Frequent_screen_refreshes_use_active_time_and_a_steady_countdown()
    {
        var display = new CopyProgressDisplay("Backing up files");
        var updates = new List<string>();
        for (var tick = 0; tick < 30 * 8; tick++)
        {
            var second = tick / 8;
            var sample = Sample(second, 30 - second, 40 - second) with
            {
                ActiveElapsed = TimeSpan.FromSeconds(tick / 8d),
                Eta = new(TimeSpan.FromSeconds(30 - second), TimeSpan.FromSeconds(40 - second), EtaConfidence.Low)
            };
            var text = display.Update(sample).Timing;
            if (updates.LastOrDefault() != text) updates.Add(text);
        }
        Assert.Equal(["Estimating time remaining…", "About 30s remaining", "About 25s remaining",
            "About 20s remaining", "About 15s remaining", "About 10s remaining", "Less than 10s remaining"], updates);
    }

    [Fact]
    public void Unavailable_workload_does_not_leave_a_stale_forecast_indefinitely()
    {
        var display = new CopyProgressDisplay("Backing up files");
        for (var second = 0; second <= 3; second++)
            display.Update(Sample(second, 30, 160));
        Assert.DoesNotContain("About", display.Update(Sample(14, 0, 0) with { Eta = default }).Timing);
    }

    private static ProgressSnapshot Sample(int elapsed, int minimum, int maximum) => Initial with
    {
        Phase = OperationPhase.Copying,
        ActiveElapsed = TimeSpan.FromSeconds(elapsed),
        Eta = new(TimeSpan.FromSeconds(minimum), TimeSpan.FromSeconds(maximum), EtaConfidence.Medium)
    };
}
