using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class RestoreIoTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Retry_keeps_unfinished_folder_details_and_reuses_created_parents(bool cancel)
    {
        Directory.CreateDirectory(From("Album"));
        const string photo = @"Album\photo.jpg";
        File.WriteAllText(From(photo), "original");
        var session = Compare();
        var plan = Build(session);
        using var stop = new CancellationTokenSource();
        var engine = Engine((stage, _) =>
        {
            if (cancel && stage == CopyCheckpoint.DirectoryCreated) stop.Cancel();
            if (!cancel && stage == CopyCheckpoint.BeforeDirectoryMetadata)
                throw new IOException("Cannot set folder dates");
        });
        RunReport first;
        using (File.Open(From(photo), FileMode.Open, FileAccess.Read, FileShare.None))
            first = engine.Execute(plan.ApproveRestore(session), new(stop.Token), new(plan));
        Assert.Equal(cancel, first.Interrupted);
        Assert.Equal(RunStatus.IncompleteMetadata, first.Results[0]);
        Assert.True(engine.CanRetry(first));

        SyncPlan Retry(RunReport run) => PlanBuilder.Retry(run.Plan,
            Enumerable.Range(0, run.Results.Length).Where(run.IsRetryable).ToHashSet(),
            disk.Details(target).AllocationUnit, run.CreatedDirectories);

        var retry = Retry(first);
        Assert.Equal(photo, Assert.Single(retry.Operations).RelativePath);
        var interrupted = first.WithRetry(Engine().Execute(retry.ApproveRestore(session),
            new(new CancellationToken(true)), new(retry)));
        Assert.True(interrupted.Interrupted);
        Assert.True(engine.CanRetry(interrupted));
        Assert.Equal(first.Issues, interrupted.Issues);
        var final = interrupted.WithRetry(Run(session, Retry(interrupted)));
        Assert.True(final.RetrySucceeded);
        Assert.False(final.Successful);
        Assert.False(final.Interrupted);
        Assert.False(engine.CanRetry(final));
        Assert.Equal(1, final.ErrorCount);
        Assert.Equal<RunStatus>([RunStatus.IncompleteMetadata, RunStatus.Completed], final.Results);
        Assert.Equal(first.CreatedDirectories[0], final.CreatedDirectories[0]);
        var issue = Assert.Single(final.Issues);
        Assert.Equal("Album", issue.Path);
        Assert.Contains("attributes", issue.Message);
        Assert.Equal("original", File.ReadAllText(To(photo)));
    }
}
