using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class WorkflowSafetyTests
{
    [Theory]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.CompletedCleanupPending)]
    [InlineData(RunStatus.CompletedRecoveryPending)]
    [InlineData(RunStatus.RecoveryRequired)]
    [InlineData(RunStatus.IncompleteMetadata)]
    public void Retry_never_reinstalls_files_or_finishes_folder_metadata(RunStatus status)
    {
        var run = Report(status);
        Assert.False(run.HasRetryCandidates());
        Assert.False(run.IsRetryable(0));
    }

    [Theory]
    [InlineData(RunStatus.Pending)]
    [InlineData(RunStatus.Skipped)]
    [InlineData(RunStatus.Failed)]
    public void Retry_requires_failed_or_unfinished_work_and_no_outstanding_recovery(RunStatus status)
    {
        var run = Report(status, RunStatus.Completed, RunStatus.IncompleteMetadata, RunStatus.CompletedCleanupPending);
        Assert.True(run.HasRetryCandidates());
        Assert.Equal([0], Enumerable.Range(0, run.Results.Length).Where(run.IsRetryable));
        Assert.False((run with { DryRun = true }).HasRetryCandidates());
        Assert.False(Report(status, RunStatus.CompletedRecoveryPending).HasRetryCandidates());
        Assert.False(Report(RunStatus.RecoveryRequired, status).HasRetryCandidates());
    }

    [Fact]
    public void Compact_window_can_be_saved_but_invalid_placement_is_rejected()
    {
        new AppSettings { Window = new(0, 0, 640, 340, false) }.Validate();
        Assert.Throws<ArgumentException>(() => new AppSettings { Window = new(0, 0, double.NaN, 460, false) }.Validate());
    }

    private static RunReport Report(params RunStatus[] results) =>
        new(ProgressTests.Plan(results.Length, _ => 32), [.. results], [], 0, 1, true, false, new Dictionary<int, DirectoryIdentity>());
}
