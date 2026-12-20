using System.Windows;
using System.Windows.Controls;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task Compare_all_reloads_saved_settings_and_manual_mode_retains_the_profile() => Scenario(async test =>
    {
        var (profile, _) = PrepareWorkflow(test);
        var model = test.Model;
        await CompareSavedSettings(model, Application.Current, profile, test.Target, test.Root);
        model.RunCommand("Manual");
        Assert.Null(model.ActiveProfile);
        Assert.False(model.HasComparison);
        Assert.Equal(profile.Id, Assert.Single(test.Store.LoadProfiles().Value).Id);
        model.BackupPath = Path.Combine(test.Source, "Designs");
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.BackupError.Length != 0);
        Assert.False(model.HasComparison);
        Assert.Empty(model.VolumeText);
        Assert.False(model.Commands["Report"].CanExecute(null));
        model.OriginalPath = Path.Combine(test.Root, "missing source");
        model.BackupPath = test.Target;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.OriginalError.Length != 0);
        Assert.False(model.HasComparison);
    });

    [Fact]
    public Task Export_uses_only_the_active_tab() => Scenario(async test =>
    {
        PrepareWorkflow(test);
        await CompareFixture(test.Model);
        await CheckActiveTabExports(test.Model, test.Root);
        test.Model.OriginalPath = "";
        Assert.False(test.Model.CanExport);
        test.Model.ResultTab = 1;
        Assert.True(test.Model.CanExport);
    });

    [Fact]
    public Task Fresh_backup_collision_keeps_input_and_requires_new_approval() => Scenario(async test =>
    {
        var (_, path) = PrepareWorkflow(test);
        await FreshBackupCorrection(test.Model, Application.Current, path, test.Root);
    });

    [Fact]
    public Task Retry_only_copies_unfinished_work_and_rescans_keep_results_stale() => Scenario(async test =>
    {
        var (_, path) = PrepareWorkflow(test);
        await CompareFixture(test.Model);
        await RetryThenRescan(test.Model, Application.Current, path, test.Target);
    });

    [Fact]
    public Task Page_and_filter_changes_reject_stale_rows_and_cancellation_retains_retry() => Scenario(async test =>
    {
        var model = test.Model;
        var app = Application.Current;
        PrepareWorkflow(test);
        await DriveDialogs(app, model, "Settings", ("Settings", dialog =>
        {
            ById<TextBox>(dialog, "PageSize").Text = "100";
            Click(ById<Button>(dialog, "Save"));
        }));
        File.Copy(Path.Combine(test.Source, "item.txt"), Path.Combine(test.Target, "item.txt"));
        Directory.CreateDirectory(Path.Combine(test.Target, "Designs"));
        await CheckPageAndFilterScope(model, test.Source, test.Target);
        await DriveDialogs(app, model, "Apply", ("PlanReview", dialog => Click(ById<Button>(dialog, "ApprovePlan"))));
        await WaitFor(() => model.HasProgress && model.Commands["Pause"].CanExecute(null));
        model.RunCommand("Pause");
        await WaitFor(() => model.ProgressHeading == "Paused");
        model.RunCommand("Cancel");
        await WaitFor(() => model.Idle && model.ResultTab == 1);
        Assert.True(model.IsApplied);
        Assert.True(model.CanRetry);
        Assert.False(model.HasProgress);
        model.ResultTab = 0;
        model.Highlight([model.Rows.Single(row => row.Name == "Designs")]);
        model.RunCommand("Recursive");
        model.RunCommand("Cancel");
        await WaitFor(() => model.Idle);
        Assert.True(model.IsApplied);
        Assert.False(model.Commands["Apply"].CanExecute(null));
    });

    private static (Profile Saved, string Path) PrepareWorkflow(DesktopCase test)
    {
        var profile = new Profile
        {
            OriginalPath = test.Source, Name = "Projects", Destination = new WindowsFileSystem().Identify(test.Target).Binding,
            Comparison = new() { Depth = 1, Mode = ComparisonMode.Smart },
            Copy = new() { Retries = 0, Verification = VerificationMode.Sha256 }
        };
        test.Store.SaveProfiles([profile]);
        test.Model.Profiles.Add(profile);
        test.Model.ActiveProfile = profile;
        var folder = Directory.CreateDirectory(Path.Combine(test.Source, "Designs")).FullName;
        File.WriteAllText(Path.Combine(folder, "nested.txt"), "unchanged source");
        var path = Path.Combine(test.Source, "item.txt");
        File.WriteAllText(path, "copy me");
        return (profile, path);
    }

    private static async Task CompareFixture(MainViewModel model)
    {
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Count == 2);
    }

    private static async Task CompareSavedSettings(MainViewModel model, Application app, Profile saved, string target, string work)
    {
        model.Mode = ComparisonMode.Strict;
        model.OriginalPath = Path.Combine(work, "unsaved");
        model.Depth = model.Depths.Single(depth => depth.Depth is null && !depth.Custom);
        Assert.True(model.IsModified);
        await DriveDialogs(app, model, "CompareAll", ("Confirmation", dialog => dialog.Close()));
        Assert.True(model.IsModified);
        Assert.False(model.HasComparison);

        await DriveDialogs(app, model, "CompareAll",
            ("Confirmation", dialog => Click(ById<Button>(dialog, "Confirm"))),
            ("ProfileResults", dialog => dialog.Close()));
        Assert.Equal(saved.Id, model.ActiveProfile?.Id);
        Assert.False(model.IsModified);
        Assert.Equal(saved.OriginalPath, model.OriginalPath);
        Assert.Equal(saved.Comparison.Mode, model.Mode);
        Assert.Equal(saved.Comparison.Depth, model.Depth.Depth);
        Assert.Equal(target, model.BackupPath);
        Assert.Contains(saved.Name, model.Status);
        Assert.Equal(2, model.Rows.Count);
        Assert.Contains(model.Rows, row => row.Entry.Scan == ScanState.Unscanned);
        Assert.Contains("1 new folder", model.Summary);
        Assert.False(model.Commands["Rescan"].CanExecute(null));
        Assert.False(model.Commands["Verify"].CanExecute(null));
        var originalRows = model.Rows;
        await DriveDialogs(app, model, "Settings", ("Settings", dialog => Click(ById<Button>(dialog, "Save"))));
        await DriveDialogs(app, model, "Exclusions", ("Exclusions", dialog => Click(ById<Button>(dialog, "SaveRules"))));
        Assert.Same(originalRows, model.Rows);
        await DriveDialogs(app, model, "Rename", ("RenameMethod", dialog => Click(ById<Button>(dialog, "Cancel"))));
        Assert.True(model.Idle);
        Assert.Same(originalRows, model.Rows);
    }

    private static async Task CheckActiveTabExports(MainViewModel model, string work)
    {
        model.ResultTab = 1;
        var invalid = Path.Combine(work, "missing.csv");
        Assert.False(model.Commands["Report"].CanExecute(null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.ExportActiveTab(invalid));
        Assert.False(File.Exists(invalid));
        model.ResultTab = 0;
        model.RunCommand("DryRun");
        await WaitFor(() => model.Idle && model.HasReport);
        Assert.False(model.CanRetry);
        Assert.False(model.Commands["Apply"].CanExecute(null));
        var report = Path.Combine(work, "validation.csv");
        await model.ExportActiveTab(report);
        Assert.Contains("Dry run", File.ReadAllText(report));
        model.ResultTab = 0;
        var comparison = Path.Combine(work, "rows.csv");
        await model.ExportActiveTab(comparison);
        Assert.Contains("Verification", File.ReadAllText(comparison));
        Assert.DoesNotContain("Dry run", File.ReadAllText(comparison));
        Assert.False(File.Exists(invalid));
    }

    private static async Task FreshBackupCorrection(MainViewModel model, Application app, string source, string work)
    {
        var occupied = Directory.CreateDirectory(Path.Combine(work, "Occupied")).FullName;
        var file = Path.Combine(occupied, Path.GetFileName(source));
        File.WriteAllText(file, "leave intact");
        var empty = Directory.CreateDirectory(Path.Combine(work, "Empty")).FullName;
        await DriveDialogs(app, model, "FreshBackup",
            ("FreshBackup", dialog =>
            {
                ById<TextBox>(dialog, "FreshOriginal").Text = source;
                ById<TextBox>(dialog, "FreshParent").Text = occupied;
                Click(ById<Button>(dialog, "PrepareFresh"));
            }),
            ("FreshBackup", dialog =>
            {
                Assert.Equal(source, ById<TextBox>(dialog, "FreshOriginal").Text);
                var parent = ById<TextBox>(dialog, "FreshParent");
                Assert.Equal(occupied, parent.Text);
                Assert.NotEmpty(ById<TextBlock>(dialog, "FreshError").Text);
                parent.Text = empty;
                Click(ById<Button>(dialog, "PrepareFresh"));
            }),
            ("PlanReview", dialog =>
            {
                Assert.Contains(Path.Combine(empty, Path.GetFileName(source)), ById<TextBox>(dialog, "PlanDestination").Text);
                dialog.Close();
            }));
        Assert.Equal("leave intact", File.ReadAllText(file));
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
    }

    private static async Task RetryThenRescan(MainViewModel model, Application app, string path, string target)
    {
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await DriveDialogs(app, model, "Apply", ("PlanReview", Approve));
            await WaitFor(() => model.Idle && model.IsApplied && model.ResultTab == 1);
            Assert.True(model.CanRetry);
            Assert.False(model.Commands["Apply"].CanExecute(null));
        }
        await DriveDialogs(app, model, "Retry", ("PlanReview", Approve));
        var installed = Path.Combine(target, Path.GetFileName(path));
        await WaitFor(() => model.Idle && File.Exists(installed) && !model.CanRetry);
        Assert.Contains("2 completed", model.ReportSummary);
        Assert.Equal("copy me", File.ReadAllText(installed));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(target, "Designs")));
        model.ResultTab = 0;
        foreach (var action in new[] { "Rescan", "Verify" })
        {
            var folder = model.Rows.Single(row => row.Name == "Designs");
            model.Highlight([folder]);
            Assert.True(model.Commands[action].CanExecute(null));
            model.RunCommand(action);
            await WaitFor(() => model.Idle && model.Commands["Rescan"].CanExecute(null));
            Assert.True(model.IsApplied);
            Assert.False(model.Commands["Apply"].CanExecute(null));
            Assert.False(model.CanRetry);
        }
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && !model.IsApplied && model.Rows.Count == 2);
        var untouched = model.Rows.Single(row => row.Name == "Designs");
        model.Highlight([untouched]);
        model.RunCommand("Prepare");
        await WaitFor(() => model.Idle && model.Rows.Any(row => row.Name == "nested.txt"));
        Assert.True(model.Commands["Apply"].CanExecute(null));

        static void Approve(Window dialog)
        {
            var approve = ById<Button>(dialog, "ApprovePlan");
            Assert.False(approve.IsDefault);
            Click(approve);
        }
    }

    private static async Task CheckPageAndFilterScope(MainViewModel model, string source, string target)
    {
        for (var i = 0; i < 111; i++)
            File.WriteAllText(Path.Combine(source, $"new-{i:D3}.txt"), "new");
        model.Flat = true;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Count == 100 && model.Commands["Next"].CanExecute(null));
        var offPage = model.Rows.First(row => row.Name.StartsWith("new-", StringComparison.Ordinal));
        model.RunCommand("Next");
        Assert.True(model.Commands["Previous"].CanExecute(null));
        offPage.Picked = false;
        var before = model.Rows;
        var last = before.Single(row => row.Name == "new-110.txt");
        model.Highlight([last]);
        last.Picked = false;
        await WaitFor(() => model.Idle && last.Picked == false);
        Assert.Same(before, model.Rows);
        Assert.True(model.Commands["Rescan"].CanExecute(null));
        model.Search = "new-002";
        Assert.False(model.Commands["Rescan"].CanExecute(null));
        model.Search = "new-001";
        await WaitFor(() => model.Rows.Count == 1 && model.Rows[0].Name == "new-001.txt");
        Assert.Contains("109", model.Selection);
        model.RunCommand("ClearFiltered");
        await WaitFor(() => model.Idle && model.Rows[0].Picked == false);
        model.RunCommand("ClearFilters");
        await WaitFor(() => model.Rows.Count == 100);
        Assert.True(model.Rows.Single(row => row.Name == offPage.Name).Picked);
        Assert.False(model.Rows.Single(row => row.Name == "new-001.txt").Picked);
        Assert.False(File.Exists(Path.Combine(target, "new-001.txt")));
        model.Search = "item.txt";
        await WaitFor(() => model.Rows.Count == 1 && model.Rows[0].Name == "item.txt");
        Assert.False(model.Commands["SelectFiltered"].CanExecute(null));
        model.RunCommand("ClearFilters");
        await WaitFor(() => model.Rows.Count == 100);
    }

    private static async Task DriveDialogs(Application app, MainViewModel model, string command,
        params (string Id, Action<Window> Respond)[] steps)
    {
        Assert.True(model.Commands[command].CanExecute(null), $"{command} unavailable. {model.Status}");
        var responses = Answer();
        model.RunCommand(command);
        await responses;

        async Task Answer()
        {
            foreach (var step in steps)
                await InspectDialog(app.MainWindow, step.Id, step.Respond);
        }
    }
}
