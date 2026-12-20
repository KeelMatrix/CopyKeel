using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task Verified_rename_workflow_reviews_moves_and_preserves_unchecked_files() => Scenario(async test =>
    {
        var model = test.Model;
        var app = (CopyKeel.App.App)Application.Current;
        Pair("old-a.txt", "new-a.txt", "match one");
        Pair("old-b.txt", "new-b.txt", "match two");
        File.WriteAllText(Path.Combine(test.Source, "ordinary.txt"), "needs copying");
        model.OriginalPath = test.Source;
        model.BackupPath = test.Target;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.HasComparison && model.Rows.Count == 5 && test.Window.FindMovesButton.IsVisible);
        await WaitFor(() => test.Window.FindMovesButton.IsEnabled);

        // Size-only analysis and a cancelled verified review cannot move anything.
        await DriveDialogs(app, model, "Rename",
            ("RenameMethod", dialog => Click(ById<Button>(dialog, "SizeOnly"))),
            ("Advisories", dialog => dialog.Close()));
        Assert.True(File.Exists(Path.Combine(test.Target, "old-a.txt")));

        await DriveDialogs(app, model, "Rename",
            ("RenameMethod", dialog => Click(ById<Button>(dialog, "HashRename"))),
            ("RenameReview", dialog =>
            {
                app.ApplyTheme(AppTheme.Light);
                dialog.Width = 850;
                dialog.Height = 530;
                dialog.UpdateLayout();
                var grid = ById<DataGrid>(dialog, "DialogList");
                Assert.Equal(2, grid.Items.Count);
                Assert.False(ById<Button>(dialog, "ReviewMoves").IsEnabled);
                var check = DesktopLayoutTests.Descendants(grid).OfType<CheckBox>()
                    .First(item => AutomationProperties.GetName(item) == "Include verified move");
                Assert.False(check.IsChecked);
                ((IToggleProvider)new CheckBoxAutomationPeer(check)).Toggle();
                Assert.True(check.IsChecked);
                Assert.Contains("1 checked", ById<TextBlock>(dialog, "MoveSelection").Text);
                Assert.True(ById<Button>(dialog, "ReviewMoves").IsEnabled);
                Click(ById<Button>(dialog, "ClearMoveChecks"));
                Assert.False(ById<Button>(dialog, "ReviewMoves").IsEnabled);
                Click(ById<Button>(dialog, "CheckAllMoves"));
                Assert.Contains("2 checked", ById<TextBlock>(dialog, "MoveSelection").Text);
                dialog.UpdateLayout();
                DesktopLayoutTests.Capture(dialog, 96, "rename-review-light");
                Click(ById<Button>(dialog, "ReviewMoves"));
            }),
            ("PlanReview", dialog =>
            {
                app.ApplyTheme(AppTheme.Dark);
                dialog.UpdateLayout();
                Assert.Contains("2 verified moves", ById<TextBlock>(dialog, "PlanCounts").Text);
                Assert.Contains("SHA-256 on both files", ById<TextBlock>(dialog, "PlanSpace").Text);
                Assert.False(ById<Button>(dialog, "ApprovePlan").IsDefault);
                Assert.Equal(2, ById<ListBox>(dialog, "MoveNames").Items.Count);
                DesktopLayoutTests.Capture(dialog, 144, "rename-plan-dark");
                Click(ById<Button>(dialog, "Cancel"));
            }));
        Assert.True(File.Exists(Path.Combine(test.Target, "old-a.txt")));
        Assert.True(File.Exists(Path.Combine(test.Target, "old-b.txt")));
        Assert.False(model.IsApplied);

        // Choose exactly one actual checkbox. The old path shown in approval
        // is the path whose existing data moves, not another selected result.
        string? previous = null, destination = null;
        await DriveDialogs(app, model, "Rename",
            ("RenameMethod", dialog => Click(ById<Button>(dialog, "HashRename"))),
            ("RenameReview", dialog =>
            {
                var grid = ById<DataGrid>(dialog, "DialogList");
                dialog.UpdateLayout();
                var check = DesktopLayoutTests.Descendants(grid).OfType<CheckBox>()
                    .First(item => AutomationProperties.GetName(item) == "Include verified move");
                ((IToggleProvider)new CheckBoxAutomationPeer(check)).Toggle();
                Assert.Contains("1 checked", ById<TextBlock>(dialog, "MoveSelection").Text);
                Click(ById<Button>(dialog, "ReviewMoves"));
            }),
            ("PlanReview", dialog =>
            {
                var text = Assert.IsType<string>(Assert.Single(ById<ListBox>(dialog, "MoveNames").Items));
                var names = text.Split("  →  ");
                previous = names[0];
                destination = names[1];
                Assert.True(File.Exists(Path.Combine(test.Target, previous)));
                Assert.False(File.Exists(Path.Combine(test.Target, destination)));
                Click(ById<Button>(dialog, "ApprovePlan"));
            }));
        await WaitFor(() => model.Idle && model.HasReport && model.ResultTab == 1);
        Assert.Equal("Backup moves complete", model.ReportHeading);
        Assert.Contains("1 of 1 files moved", model.ReportSummary);
        Assert.Contains("reused", model.ReportSummary);
        Assert.True(model.IsApplied);
        Assert.False(model.Commands["Rename"].CanExecute(null));
        Assert.False(test.Window.FindMovesButton.IsVisible);
        Assert.False(File.Exists(Path.Combine(test.Target, previous!)));
        Assert.Equal(File.ReadAllText(Path.Combine(test.Source, destination!)),
            File.ReadAllText(Path.Combine(test.Target, destination!)));
        Assert.True(File.Exists(Path.Combine(test.Target, previous == "old-a.txt" ? "old-b.txt" : "old-a.txt")));
        Assert.False(File.Exists(Path.Combine(test.Target, "ordinary.txt")));
        var export = Path.Combine(test.Root, "moves.csv");
        await model.ExportActiveTab(export);
        var report = File.ReadAllText(export);
        Assert.Contains("Previous path", report);
        Assert.Contains(previous!, report);
        Assert.Contains(destination!, report);
        Assert.Contains("MoveFile", report);
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && !model.IsApplied);
        Assert.True(model.Commands["Apply"].CanExecute(null));

        void Pair(string old, string renamed, string content)
        {
            var source = Path.Combine(test.Source, renamed);
            var target = Path.Combine(test.Target, old);
            File.WriteAllText(source, content);
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours(-3));
            File.Copy(source, target);
            File.SetAttributes(target, File.GetAttributes(source));
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
        }
    });
}

