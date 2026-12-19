using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class ResultPresentationTests
{
    private static readonly ComparisonEntry Folder = new(3, 1, "Archive", 180,
        new FileStamp(0, 0, FileAttributes.Directory), null,
        new(ComparisonStatus.NewDirectory, ProposedAction.Prepare), ScanState.Unscanned, true, false, 1, 1, null);

    [Fact]
    public void Deep_unscanned_folder_describes_empty_creation_and_flat_results_do_not_expand()
    {
        var tree = Row(Folder);
        Assert.InRange(tree.Indent.Left, 1d, 60d);
        Assert.True(tree.CanExpand);
        Assert.Contains("unscanned", tree.Status);
        Assert.Contains("empty", tree.Action);
        Assert.Contains("Scan and select", tree.Detail);
        var flat = Row(Folder, true);
        Assert.Equal(0, flat.Indent.Left);
        Assert.False(flat.CanExpand);
    }

    [Fact]
    public void Checkbox_refresh_keeps_identity_and_updates_current_revision_and_partial_state()
    {
        long? calledAt = null;
        var row = new ResultRow(Folder, Folder.Name, Guid.NewGuid(), new(3, 1), 1, true, false,
            (sender, _) => calledAt = sender.Revision);
        Assert.True(row.Picked);
        row.Refresh(Folder with { Scan = ScanState.Complete, CandidateCount = 4 }, 2);
        Assert.Null(row.Picked);
        Assert.Contains("1 of 4", row.SelectionHelp);
        row.Refresh(row.Entry, 3);
        row.Picked = true;
        Assert.Equal(3, calledAt);
        Assert.True(row.Expanded);
    }

    [Fact]
    public void Installed_link_cleanup_message_keeps_saved_location_and_raw_error()
    {
        const string raw = @"The link was installed, but the old item could not be completely removed. Check folder\Archive (saved a123) in the backup folder. Cannot read attributes. Access is denied (Windows error 5).";
        var issue = new ReportIssue(new("Archive", OperationPhase.Cleanup, raw, false));
        Assert.Contains("denied access", issue.Guidance);
        Assert.Contains("link was installed", issue.Guidance);
        Assert.Contains(@"folder\Archive (saved a123)", issue.Guidance);
        Assert.Equal(raw, issue.Message);
        Assert.Equal("Error", issue.Severity);
    }

    private static ResultRow Row(ComparisonEntry entry, bool flat = false) =>
        new(entry, entry.Name, Guid.NewGuid(), new(3, 1), 1, false, flat, (_, _) => { });
}
