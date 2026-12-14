using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class AutomaticRestoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"CopyKeel-restore-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_destination_restores_the_previous_file_despite_ambiguous_staging(bool preserveVersions)
    {
        var (state, target, staged) = InterruptAfterMovingPrevious(preserveVersions);
        File.WriteAllText(staged, "Unrelated staging contents");
        Assert.False(File.Exists(target));

        var first = state.Recovery.Reconcile();
        Assert.Equal(0, first.Resolved);
        Assert.Contains("changed or unidentified artifact", Assert.Single(first.Warnings), StringComparison.Ordinal);
        Assert.Equal("Previous backup", File.ReadAllText(target));
        Assert.Equal("Unrelated staging contents", File.ReadAllText(staged));

        Assert.Single(state.Recovery.Reconcile().Warnings);
        Assert.Equal("Previous backup", File.ReadAllText(target));
        Assert.Equal("Unrelated staging contents", File.ReadAllText(staged));

        var review = Assert.Single(state.Recovery.Review());
        Assert.False(state.Recovery.Resolve(review, RecoveryReviewAction.PreserveConflicts).Resolved);
        review = Assert.Single(state.Recovery.Review());
        Assert.Equal("Unrelated staging contents", File.ReadAllText(Assert.Single(review.PreservedFiles)));
        Assert.True(state.Recovery.Resolve(review, RecoveryReviewAction.Complete).Resolved);
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Fact]
    public void Recovery_does_not_restore_an_unidentified_previous_file()
    {
        var (state, target, staged) = InterruptAfterMovingPrevious(preserveVersions: false);
        var rollback = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!, ".copykeel-rollback-*"));
        File.WriteAllText(rollback, "Unexpected rollback contents");
        Assert.Single(state.Recovery.Reconcile().Warnings);
        Assert.False(File.Exists(target));
        Assert.Equal("Unexpected rollback contents", File.ReadAllText(rollback));
        Assert.Equal("Replacement payload", File.ReadAllText(staged));
    }

    private (LocalState State, string Target, string Staged) InterruptAfterMovingPrevious(bool preserveVersions)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "Original")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        var target = Path.Combine(backup, "fixture.txt");
        File.WriteAllText(Path.Combine(source, "fixture.txt"), "Replacement payload");
        File.WriteAllText(target, "Previous backup");
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-1));

        var disk = new WindowsFileSystem();
        var state = new LocalState(Path.Combine(root, "State"));
        var control = new OperationControl(CancellationToken.None);
        var session = new ComparisonService(disk).Compare(disk.Identify(source), disk.Identify(backup), new(), control, new());
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { PreserveVersions = preserveVersions }, 4096);
        var engine = new CopyEngine(disk, state.Recovery)
        {
            Checkpoint = (phase, _) =>
            {
                if (phase == CopyCheckpoint.PreviousMoved)
                    throw new SimulatedInterruption();
            }
        };
        var interrupted = Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        Assert.IsType<SimulatedInterruption>(Assert.Single(interrupted.Flatten().InnerExceptions));
        return (state, target, Assert.Single(Directory.GetFiles(backup, ".copykeel-tmp-*")));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed class SimulatedInterruption : Exception;
}
