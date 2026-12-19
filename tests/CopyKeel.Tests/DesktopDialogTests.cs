using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    private static void CheckFooter(Window dialog)
    {
        dialog.Width = dialog.MinWidth;
        dialog.Height = 368;
        dialog.UpdateLayout();
        foreach (var action in Elements<Button>(ById<FrameworkElement>(dialog, "DialogActions")))
        {
            var start = action.TranslatePoint(new Point(), dialog);
            Assert.True(action.IsVisible && action.ActualWidth > 0);
            Assert.InRange(start.X, 0, dialog.ActualWidth - action.ActualWidth + 1);
            Assert.InRange(start.Y, 0, dialog.ActualHeight - action.ActualHeight + 1);
        }
        DesktopLayoutTests.Capture(dialog, 192, "compact-" + AutomationProperties.GetAutomationId(dialog));
    }

    private static async Task Settings(DesktopCase test)
    {
        ((CopyKeel.App.App)Application.Current).ApplyTheme(AppTheme.Light);
        var inspection = InspectDialog(test.Window, "Settings", dialog =>
        {
            Assert.Equal("Settings", dialog.Title);
            DesktopLayoutTests.Capture(dialog, 96, "settings");
            CheckFooter(dialog);
            var scroll = ById<ScrollViewer>(dialog, "DialogScroll");
            var advanced = ById<Expander>(dialog, "Advanced");
            Assert.False(advanced.IsExpanded);
            advanced.IsExpanded = true;
            dialog.UpdateLayout();
            Assert.True(scroll.ScrollableHeight > 0);
            string[] options = ["Theme", "PageSize", "Verification", "Versions", "ExcludeHidden", "ExcludeSystem",
                "Tolerance", "EnumerationWorkers", "HashWorkers", "CopyWorkers", "Retries"];
            foreach (var id in options)
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(ById<Control>(dialog, id))));
            var retries = ById<TextBox>(dialog, "Retries");
            var apply = ById<Button>(dialog, "Apply");
            retries.Text = "99999999999999999";
            advanced.IsExpanded = false;
            Click(apply);
            Assert.True(advanced.IsExpanded);
            Assert.True(ById<TextBlock>(dialog, "RetriesError").IsVisible);
            Assert.Equal(retries.Text.Length, retries.SelectionLength);
            retries.Text = "2";
            var page = ById<TextBox>(dialog, "PageSize");
            page.Text = "99";
            Click(apply);
            Assert.True(ById<TextBlock>(dialog, "PageSizeError").IsVisible);
            Assert.NotEqual(99, test.Model.Settings.PageSize);
            page.Text = "250";
            Click(apply);
            Assert.True(dialog.IsVisible);
            Assert.Equal(250, test.Model.Settings.PageSize);
            Assert.Equal(250, test.Store.LoadSettings().Value.PageSize);
            page.Text = "400";
            Click(ById<Button>(dialog, "Cancel"));
        });
        test.Model.RunCommand("Settings");
        await inspection;
        Assert.Equal(250, test.Model.Settings.PageSize);
    }

    private static async Task LinkChoices(MainWindow window, SyncPlan linkPlan)
    {
        ((CopyKeel.App.App)Application.Current).ApplyTheme(AppTheme.Dark);
        var dialogs = new Dialogs(window);
        var view = InspectDialog(window, "PlanReview", dialog =>
        {
            DesktopLayoutTests.Capture(dialog, 96, "link-approval");
            CheckFooter(dialog);
            var names = ById<ListBox>(dialog, "LinkNames");
            Assert.Contains("blocked  →  blocked (saved ", Assert.IsType<string>(Assert.Single(names.Items.Cast<object>())));
            Assert.False(ById<Button>(dialog, "ApprovePlan").IsDefault);
            Assert.False(ById<Button>(dialog, "DeleteDisplaced").IsDefault);
        });
        Assert.Null(await dialogs.ConfirmPlan(linkPlan));
        await view;

        var keep = InspectDialog(window, "PlanReview", dialog => Click(ById<Button>(dialog, "ApprovePlan")));
        var saved = Assert.IsType<SyncPlan>(await dialogs.ConfirmPlan(linkPlan));
        await keep;
        Assert.False(Assert.Single(saved.Operations, operation => operation.Keep is not null).Keep!.RemoveAfterInstall);

        Task? irreversible = null;
        var remove = InspectDialog(window, "PlanReview", dialog =>
        {
            irreversible = InspectDialog(dialog, "Confirmation", prompt =>
            {
                CheckFooter(prompt);
                var action = ById<Button>(prompt, "Confirm");
                Assert.False(action.IsDefault);
                Click(action);
            });
            Click(ById<Button>(dialog, "DeleteDisplaced"));
        });
        var removed = await dialogs.ConfirmPlan(linkPlan);
        await remove;
        await irreversible!;
        Assert.NotNull(removed);
        Assert.True(Assert.Single(removed.Operations, operation => operation.Keep is not null).Keep!.RemoveAfterInstall);
        Assert.False(Assert.Single(linkPlan.Operations, operation => operation.Keep is not null).Keep!.RemoveAfterInstall);
    }

    [Fact]
    public Task Every_displaced_name_can_be_reviewed_before_deletion() => Scenario(async test =>
    {
        var disk = new WindowsFileSystem();
        var original = disk.Identify(test.Source);
        var backup = disk.Identify(test.Target);
        for (var index = 0; index < 51; index++)
        {
            var name = $"link-{index:D2}";
            SymbolicLinkTests.GiveLink(original, name, SymbolicLinkStamp.WindowsTag, "target", directory: true);
            File.WriteAllText(Path.Combine(test.Target, name), "existing");
        }
        var session = new ComparisonService(disk).Compare(original, backup, new(), new(CancellationToken.None), new());
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096, availableBytes: disk.Details(backup).AvailableBytes);
        var inspection = InspectDialog(test.Window, "PlanReview", dialog =>
        {
            var list = ById<ListBox>(dialog, "LinkNames");
            var values = list.Items.Cast<string>().ToList();
            var next = ById<Button>(dialog, "NextLinks");
            Click(next);
            Assert.False(next.IsEnabled);
            values.AddRange(list.Items.Cast<string>());
            Assert.Equal(plan.Operations.Select(item => $"{item.RelativePath}  →  {KeptBackup.Name(item.RelativePath, item.Keep!.Id)}"), values);
            Click(ById<Button>(dialog, "PreviousLinks"));
            Assert.Equal(values[0], list.Items[0]);
        });
        Assert.Null(await new Dialogs(test.Window).ConfirmPlan(plan));
        await inspection;
        Assert.Equal(51, Directory.EnumerateFiles(test.Target).Count());
    });

    private static async Task FreshBackup(DesktopCase test)
    {
        var (window, model, _, _, _) = test;
        var file = Path.Combine(test.Source, "fresh.txt");
        var copy = Path.Combine(test.Target, "fresh.txt");
        File.WriteAllText(file, "fresh copy");
        var choose = InspectDialog(window, "FreshBackup", dialog =>
        {
            var source = ById<TextBox>(dialog, "FreshOriginal");
            source.Text = "relative-file.txt";
            var prepare = ById<Button>(dialog, "PrepareFresh");
            Assert.False(prepare.IsEnabled);
            source.Text = file;
            ById<TextBox>(dialog, "FreshParent").Text = test.Source; // overlap
            Click(prepare);
        });
        model.RunCommand("FreshBackup");
        await choose;
        await InspectDialog(window, "FreshBackup", dialog =>
        {
            DesktopLayoutTests.Capture(dialog, 96, "fresh-correction");
            Assert.Equal(file, ById<TextBox>(dialog, "FreshOriginal").Text);
            Assert.Equal(test.Source, ById<TextBox>(dialog, "FreshParent").Text);
            Assert.False(string.IsNullOrWhiteSpace(ById<TextBlock>(dialog, "FreshError").Text));
            ById<TextBox>(dialog, "FreshParent").Text = test.Target;
            Assert.Equal(copy, ById<TextBox>(dialog, "FreshDestination").Text);
            Click(ById<Button>(dialog, "PrepareFresh"));
        });
        await InspectDialog(window, "PlanReview", dialog =>
        {
            Assert.Contains(file, ById<TextBox>(dialog, "PlanSource").Text);
            Assert.Contains(copy, ById<TextBox>(dialog, "PlanDestination").Text);
            Assert.False(File.Exists(copy));
            Click(ById<Button>(dialog, "ApprovePlan"));
        });
        await WaitFor(() => model.Idle && File.Exists(copy));
        Assert.Equal("fresh copy", File.ReadAllText(copy));
    }

    private static async Task ReviewAndVersions(DesktopCase test)
    {
        var dialogs = new Dialogs(test.Window);
        var disk = new WindowsFileSystem();
        var source = disk.Identify(test.Source);
        var backup = disk.Identify(test.Target);
        File.WriteAllText(Path.Combine(test.Source, "review.txt"), "4abc");
        File.WriteAllText(Path.Combine(test.Target, "review.txt"), "56789");
        var session = new ComparisonService(disk).Compare(source, backup, new() { Mode = ComparisonMode.Strict },
            new(CancellationToken.None), new());
        var id = Assert.Single(session.Traverse());
        var item = session.Get(id);
        var preview = InspectDialog(test.Window, "ReviewItem", dialog =>
        {
            Assert.Contains("4", ById<TextBlock>(dialog, "OriginalEvidence").Text);
            Assert.Contains("5", ById<TextBlock>(dialog, "BackupEvidence").Text);
            Assert.DoesNotContain("SHA-256", ById<TextBlock>(dialog, "ReviewEvidence").Text);
            Assert.False(ById<Button>(dialog, "SelectOriginal").IsDefault);
        });
        Assert.Equal(IssueAction.Close, dialogs.ReviewIssue(item.Name, item, ComparisonIssue.For(item)!, true, _ => Task.FromResult("")));
        await preview;

        var bulk = InspectDialog(test.Window, "BulkReview", dialog =>
        {
            var details = ById<TextBox>(dialog, "SelectionDetails").Text;
            Assert.Contains(Path.Combine(test.Target, "review.txt"), details);
            Assert.False(ById<Button>(dialog, "SelectOriginals").IsDefault);
        });
        Assert.False(dialogs.ConfirmReviews(session, [id]));
        await bulk;
        session.ApproveReview(id);
        var noSpace = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096, availableBytes: 0);
        var lowSpace = InspectDialog(test.Window, "PlanReview", dialog =>
        {
            Assert.False(ById<Button>(dialog, "ApprovePlan").IsEnabled);
            Assert.True(ById<TextBlock>(dialog, "InsufficientSpace").IsVisible);
            Assert.True(ById<TextBlock>(dialog, "ReplacementWarning").IsVisible);
        });
        Assert.Null(await dialogs.ConfirmPlan(noSpace));
        await lowSpace;

        var version = new SavedVersion("review.txt", DateTimeOffset.UtcNow.AddDays(-2), 4);
        var select = InspectDialog(test.Window, "Versions", dialog =>
        {
            DesktopLayoutTests.Capture(dialog, 96, "versions");
            var delete = ById<Button>(dialog, "DeleteVersion");
            Assert.False(delete.IsEnabled);
            Assert.False(ById<Button>(dialog, "ExportVersion").IsEnabled);
            Assert.False(ById<Button>(dialog, "RestoreVersion").IsEnabled);
            ById<DataGrid>(dialog, "DialogList").SelectedItem = version;
            Assert.True(delete.IsEnabled);
            Assert.False(delete.IsDefault);
        });
        Assert.Null(dialogs.Versions(new([version], [])));
        await select;
        foreach (var restore in new[] { true, false })
        {
            var path = restore ? version.RelativePath : "exported.txt";
            var plan = PlanBuilder.ArchiveTransfer(source, backup, Guid.NewGuid(), "internal-vault-file", path,
                item.Original!.Value, restore ? item.Backup : null, [], new() { PreserveVersions = restore }, 4096,
                availableBytes: 200_000_000);
            var approval = InspectDialog(test.Window, "PlanReview", dialog =>
            {
                var display = ById<TextBox>(dialog, "PlanSource").Text;
                Assert.DoesNotContain(source.DisplayPath, display);
                Assert.DoesNotContain("internal-vault-file", display);
                Assert.Contains(version.RelativePath, display);
                Assert.Contains(version.SavedUtc.ToLocalTime().ToString("G"), display);
                Assert.Contains(Path.Combine(test.Target, path), ById<TextBox>(dialog, "PlanDestination").Text);
                Assert.Equal(restore, Elements<TextBlock>(dialog).Any(item => AutomationProperties.GetAutomationId(item) == "ReplacementWarning"));
                Assert.False(ById<Button>(dialog, "ApprovePlan").IsDefault);
            });
            Assert.Null(await dialogs.ConfirmPlan(plan, version: version, restore: restore));
            await approval;
        }
    }

    private static async Task AnalysisAndRecovery(DesktopCase test)
    {
        var dialogs = new Dialogs(test.Window);
        foreach (var (id, expected) in new (string, bool?)[] { ("Cancel", null), ("SizeOnly", false), ("HashRename", true) })
        {
            var check = InspectDialog(test.Window, "RenameMethod", dialog =>
            {
                Assert.True(ById<Button>(dialog, "Cancel").IsCancel);
                Click(ById<Button>(dialog, id));
            });
            Assert.Equal(expected, dialogs.ChooseRenameVerification());
            await check;
        }

        var result = new AdvisoryResult(Enumerable.Range(0, 501)
            .Select(index => new AdvisoryGroup("Match", 20, 1, 1, [$"example-{index}"])).ToArray(), [], 12);
        var inspect = InspectDialog(test.Window, "Advisories", dialog =>
        {
            Assert.Equal(500, ById<DataGrid>(dialog, "DialogList").Items.Count);
            Assert.Contains("example-0", ById<TextBox>(dialog, "SelectionDetails").Text);
        });
        dialogs.ShowAdvisories(result, duplicates: false, complete: false);
        await inspect;

        var recovery = new RecoveryReviewItem(Guid.NewGuid(), Path.Combine(test.Target, "sample.txt"), "NTFS fixture", "Prepared",
            new("sample.txt", "vacant", RecoveryFileState.Absent),
            new("previous", "recorded details", RecoveryFileState.Present), new("temporary", "unknown"),
            "test digest", "Review the previous copy.", [], [RecoveryReviewAction.RestorePrevious], true);
        var review = InspectDialog(test.Window, "Recovery", dialog =>
        {
            DesktopLayoutTests.Capture(dialog, 144, "recovery");
            Assert.Equal("sample.txt", ById<TextBlock>(dialog, "RecoveryName").Text);
            Assert.False(ById<Expander>(dialog, "EvidenceDetails").IsExpanded);
            Assert.Contains("test digest", ById<TextBox>(dialog, "RecoveryEvidence").Text);
            Assert.Contains("previous", ById<TextBox>(dialog, "RecoveryEvidence").Text);
            Assert.False(ById<Button>(dialog, "PreserveConflicts").IsEnabled);
            Assert.False(ById<Button>(dialog, "MarkResolved").IsEnabled);
            Click(ById<Button>(dialog, "RestorePrevious"));
        });
        var choice = dialogs.ReviewRecovery([recovery], null, null);
        await review;
        Assert.Equal(RecoveryReviewAction.RestorePrevious, choice?.Action);
        var confirmation = InspectDialog(test.Window, "Confirmation", dialog => Assert.False(ById<Button>(dialog, "Confirm").IsDefault));
        Assert.False(dialogs.ConfirmRecovery(recovery, RecoveryReviewAction.RestorePrevious));
        await confirmation;
    }
}
