using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    private Task RestoreCase(Func<DesktopCase, RestoreWindow, RestoreViewModel, Task> scenario) => Scenario(async test =>
    {
        var window = new RestoreWindow(test.Window, test.Model, test.Store)
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };
        window.Show();
        var vm = Assert.IsType<RestoreViewModel>(window.DataContext);
        try
        {
            vm.Source = test.Target;
            vm.Target = test.Source;
            await scenario(test, window, vm);
        }
        finally
        {
            if (!vm.Idle)
            {
                test.Model.RunCommand("Cancel");
                await WaitFor(() => vm.Idle);
            }
            window.Close();
        }
    });

    private static async Task RunRestore(RestoreViewModel vm, string command, RestoreRow? row = null)
    {
        Assert.True(vm.Commands[command].CanExecute(row), $"{command} unavailable. {vm.Message}");
        vm.Commands[command].Execute(row);
        await WaitFor(() => vm.Idle);
    }

    private static void CaptureRestoreDialog(Window plan, int dpi, string name)
    {
        var panel = (Panel)plan.Content;
        panel.Background = (System.Windows.Media.Brush)plan.FindResource("WindowSurface");
        plan.UpdateLayout();
        DesktopLayoutTests.Capture(panel, dpi, name);
    }

    private static async Task RestoreLayout(RestoreWindow window, int width, int height, int dpi, AppTheme theme, string name)
    {
        ((CopyKeel.App.App)Application.Current).ApplyTheme(theme);
        window.Width = width;
        window.Height = height;
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ContextIdle);
        var view = window.Workspace;
        foreach (var element in new FrameworkElement[] { window.FromPath, window.ToPath, window.NewFolder,
                     window.Modes, window.DepthBox, window.Find, window.Results, window.Restore, window.SearchBox })
        {
            if (!element.IsVisible) continue;
            var origin = element.TranslatePoint(default, view);
            Assert.InRange(origin.X, -1, view.ActualWidth - element.ActualWidth + 1);
            Assert.InRange(origin.Y, -1, view.ActualHeight - element.ActualHeight + 1);
            Assert.True(element.ActualWidth > 60, element.Name);
        }
        if (window.Results.IsVisible)
            Assert.True(window.Results.ActualHeight >= 100, $"Grid height {window.Results.ActualHeight}");
        DesktopLayoutTests.Capture(view, dpi, "restore-" + name);
    }

    [Fact]
    public Task Restore_missing_photos_from_plain_folders_includes_hidden_checks_and_verifies_files() =>
        RestoreCase(async (test, window, vm) =>
        {
            Assert.Empty(test.Model.Profiles);
            Assert.True(window.FromPath.AllowDrop && window.ToPath.AllowDrop);
            Assert.Equal("From · Backup folder", AutomationProperties.GetName(window.FromPath));
            Assert.Equal("To · Restore folder", AutomationProperties.GetName(window.ToPath));
            Assert.Equal("Unlimited", vm.Depth);
            Assert.Equal(0, vm.Mode);
            Assert.False(vm.Commands["Restore"].CanExecute(null));
            await RestoreLayout(window, 1100, 720, 96, AppTheme.Light, "setup");
            for (var i = 0; i < 37; i++)
            {
                var album = $"{2020 + i / 12}\\Album {i + 1:D2}";
                var from = Directory.CreateDirectory(Path.Combine(test.Target, album)).FullName;
                var to = Directory.CreateDirectory(Path.Combine(test.Source, album)).FullName;
                File.WriteAllText(Path.Combine(from, $"IMG_{1355 + i}.jpg"), $"photo {i}");
                File.WriteAllText(Path.Combine(from, "portrait.jpg"), "backup");
                File.WriteAllText(Path.Combine(to, "portrait.jpg"), "edited");
            }
            await RunRestore(vm, "Find");
            Assert.True(vm.Ready, vm.Message);
            Assert.Equal(37, vm.Rows.Length);
            Assert.All(vm.Rows, row => Assert.True(row.Picked));
            await RestoreLayout(window, 1100, 720, 96, AppTheme.Dark, "photos");
            await RestoreLayout(window, 740, 460, 192, AppTheme.Light, "compact");
            vm.Search = "IMG_1355";
            await WaitFor(() => vm.Ready && vm.Rows.Length == 1);
            Assert.Contains("36", vm.Selection);
            await RunRestore(vm, "DryRun");
            Assert.True(vm.DryRun, vm.Message);
            Assert.True(vm.Report!.Successful);
            Assert.Equal(37, vm.Report.Plan.Operations.Length);
            Assert.Empty(Directory.GetFiles(test.Source, "IMG_*.jpg", SearchOption.AllDirectories));
            vm.ReturnToResults();
            var confirm = InspectDialogAsync(window, "RestorePlan", async plan =>
            {
                await Task.Delay(350);
                Assert.Equal(test.Target, ById<TextBox>(plan, "PlanSource").Text);
                Assert.Equal(test.Source, ById<TextBox>(plan, "PlanDestination").Text);
                Assert.Contains("37", ById<TextBlock>(plan, "PlanCounts").Text);
                Assert.False(ById<Button>(plan, "ApproveRestore").IsDefault);
                CaptureRestoreDialog(plan, 96, "restore-plan");
                Click(ById<Button>(plan, "ApproveRestore"));
            });
            await RunRestore(vm, "Restore");
            await confirm;
            Assert.True(vm.Report?.Successful, vm.Message + vm.Details);
            Assert.Equal(37, vm.Report!.Plan.Summary.Files);
            Assert.Equal(0, vm.Report!.Plan.Summary.Replacements);
            Assert.Equal(VerificationMode.Sha256, vm.Report.Plan.Options.Verification);
            Assert.All(Directory.GetFiles(test.Source, "portrait.jpg", SearchOption.AllDirectories),
                file => Assert.Equal("edited", File.ReadAllText(file)));
            Assert.Equal(37, Directory.GetFiles(test.Source, "IMG_*.jpg", SearchOption.AllDirectories).Length);
            Assert.False(vm.Commands["Retry"].CanExecute(null));
            Assert.False(vm.Commands["Restore"].CanExecute(null));
            await RestoreLayout(window, 960, 620, 144, AppTheme.Dark, "complete");
            var csv = Path.Combine(Directory.CreateDirectory(Path.Combine(test.Root, "Reports")).FullName, "restore.csv");
            await vm.ExportReport(csv);
            Assert.Contains("Restore", File.ReadAllText(csv));
            await Assert.ThrowsAsync<SafetyException>(() => vm.ExportReport(Path.Combine(test.Target, "restore.csv")));
            Assert.False(File.Exists(Path.Combine(test.Target, "restore.csv")));
        });

    [Fact]
    public Task Restore_using_profile_keeps_unsaved_edits_and_invalidates_only_an_affected_comparison() =>
        Scenario(async test =>
        {
            var (saved, _) = PrepareWorkflow(test);
            File.WriteAllText(Path.Combine(test.Target, "missing.txt"), "restored");
            var model = test.Model;
            model.Mode = ComparisonMode.Strict;
            await CompareFixtureWithBackup();
            var before = model.ActiveProfile;
            var opened = InspectDialogAsync(test.Window, "RestoreWindow", async dialog =>
            {
                var window = Assert.IsType<RestoreWindow>(dialog);
                var vm = Assert.IsType<RestoreViewModel>(window.DataContext);
                Assert.False(model.Commands["Compare"].CanExecute(null));
                window.ProfileBox.SelectedIndex = 1;
                await WaitFor(() => vm.Idle);
                Assert.Equal(test.Target, vm.Source);
                Assert.Equal(test.Source, vm.Target);
                Assert.Equal("Unlimited", vm.Depth);
                await RunRestore(vm, "Find");
                Assert.True(vm.Ready, vm.Message);
                Assert.True(model.HasComparison);
                var confirm = InspectDialog(window, "RestorePlan", plan =>
                {
                    var button = ById<Button>(plan, "ApproveRestore");
                    Assert.False(button.IsEnabled);
                    ById<CheckBox>(plan, "ConfirmDrive").IsChecked = true;
                    Click(button);
                });
                await RunRestore(vm, "Restore");
                await confirm;
                Assert.True(vm.Report?.Successful, vm.Message);
            });
            model.RunCommand("Restore");
            await opened;
            Assert.False(model.HasComparison);
            Assert.Same(before, model.ActiveProfile);
            Assert.Equal(ComparisonMode.Strict, model.Mode);
            Assert.True(model.IsModified);
            Assert.Equal(saved.OriginalPath, Assert.Single(test.Store.LoadProfiles().Value).OriginalPath);
            Assert.Equal("restored", File.ReadAllText(Path.Combine(test.Source, "missing.txt")));

            async Task CompareFixtureWithBackup()
            {
                model.RunCommand("Compare");
                await WaitFor(() => model.Idle && model.HasComparison);
                Assert.True(model.IsModified);
            }
        });

    [Fact]
    public Task Restore_uses_depth_keyboard_expansion_and_checked_subtrees_across_pages() =>
        RestoreCase(async (test, window, vm) =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(test.Target, "Photos", "Trips")).FullName;
            for (var i = 0; i < test.Model.Settings.PageSize + 1; i++)
                File.WriteAllText(Path.Combine(folder, $"image-{i:0000}.jpg"), "example");
            vm.Mode = 1;
            window.DepthBox.Text = "1";
            await RunRestore(vm, "Find");
            Assert.True(vm.Ready, vm.Message);
            var photos = Assert.Single(vm.Rows);
            Assert.True(photos.Unscanned);
            Assert.False(photos.ShowCheckbox || vm.Commands["Restore"].CanExecute(null));
            Assert.False(vm.Commands["Check"].CanExecute(null));
            var table = window.Results;
            table.SelectedItem = table.CurrentItem = photos;
            Press(Key.Enter);
            await WaitFor(() => vm.Idle);
            Assert.Equal(2, vm.Rows.Length);
            var trips = vm.Rows[1];
            Assert.True(trips.Unscanned);
            table.SelectedItem = trips;
            await RunRestore(vm, "Scan");
            Assert.True(vm.Commands["Restore"].CanExecute(null), vm.Message);
            Assert.Equal(test.Model.Settings.PageSize, vm.Rows.Length);
            var first = vm.Rows[0];
            table.SelectedItem = first;
            Press(Key.Space);
            await WaitFor(() => vm.Idle);
            Assert.All(vm.Rows, row => Assert.False(row.Picked));
            Assert.False(vm.Commands["Restore"].CanExecute(null));
            Assert.Same(first, table.SelectedItem);
            await RunRestore(vm, "Check");
            Assert.All(vm.Rows, row => Assert.True(row.Picked));
            await RunRestore(vm, "Next");
            Assert.Equal(3, vm.Rows.Length);
            Assert.True(vm.Commands["Previous"].CanExecute(null));
            var discarded = vm.Rows[^1];
            vm.Search = "no match";
            vm.Search = "image-0000.jpg";
            await WaitFor(() => vm.Ready && vm.Rows.Length == 1);
            Assert.False(vm.Rows[0].CanBrowse);
            var before = vm.Selection;
            discarded.Picked = false;
            Assert.Equal(before, vm.Selection);
            await RunRestore(vm, "Clear");
            Assert.False(vm.Commands["Restore"].CanExecute(null));
            vm.Rows[0].Picked = true;
            await WaitFor(() => vm.Idle);
            await RunRestore(vm, "DryRun");
            Assert.True(vm.Report?.Successful, vm.Message);
            Assert.Equal(1, vm.Report!.Plan.Summary.Files);
            Assert.Equal(2, vm.Report.Plan.Summary.Directories);
            Assert.Empty(Directory.EnumerateFileSystemEntries(test.Source));

            void Press(Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(table), 0, key)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                table.RaiseEvent(args);
                Assert.True(args.Handled);
            }
        });

    [Fact]
    public Task Restore_retries_keep_changed_destinations_in_the_report_and_export() =>
        RestoreCase(async (test, window, vm) =>
        {
            foreach (var name in new[] { "appeared.txt", "locked.txt", "normal.txt" })
                File.WriteAllText(Path.Combine(test.Target, name), "data");
            await RunRestore(vm, "Find");
            var appeared = Path.Combine(test.Source, "appeared.txt");
            async Task Apply(string command, bool lockSource = false)
            {
                FileStream? locked = null;
                var confirm = InspectDialog(window, "RestorePlan", plan =>
                {
                    if (lockSource) locked = File.Open(Path.Combine(test.Target, "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
                    if (command == "Restore") File.WriteAllText(appeared, "external");
                    Click(ById<Button>(plan, "ApproveRestore"));
                });
                try
                {
                    await RunRestore(vm, command);
                    await confirm;
                }
                finally { locked?.Dispose(); }
            }

            await Apply("Restore", true);
            Assert.Contains(RunStatus.RecompareRequired, vm.Report!.Results);
            Assert.True(vm.RetryAvailable);
            await Apply("Retry", true);
            Assert.True(vm.RetryAvailable);
            await Apply("Retry");
            Assert.False(vm.Report.Successful);
            Assert.False(vm.RetryAvailable);
            Assert.True(vm.HasIssues);
            Assert.Contains("attention", vm.Outcome);
            Assert.Contains("Retry succeeded", vm.Details);
            Assert.Contains("2 files", vm.Details);
            Assert.Equal(2, vm.Report.Results.Count(status => status == RunStatus.Completed));
            Assert.Equal("external", File.ReadAllText(appeared));
            Assert.Equal("appeared.txt", Assert.Single(vm.Report.Issues).Path);
            var csv = Path.Combine(Directory.CreateDirectory(Path.Combine(test.Root, "Reports")).FullName, "retry.csv");
            await vm.ExportReport(csv);
            var rows = File.ReadAllLines(csv);
            var issue = Assert.Single(rows, line => line.Contains("appeared.txt"));
            Assert.Contains("RecompareRequired", issue);
            Assert.Contains("Compare again", issue);
            Assert.Single(rows, line => line.Contains("locked.txt") && line.Contains("Completed"));
            Assert.Single(rows, line => line.Contains("normal.txt") && line.Contains("Completed"));
        });

    [Fact]
    public Task Restore_cancel_pause_retry_and_preserve_an_unrelated_comparison() =>
        RestoreCase(async (test, window, vm) =>
        {
            var host = test.Model;
            host.OriginalPath = Directory.CreateDirectory(Path.Combine(test.Root, "Other source")).FullName;
            host.BackupPath = Directory.CreateDirectory(Path.Combine(test.Root, "Other backup")).FullName;
            File.WriteAllText(Path.Combine(host.OriginalPath, "unrelated.txt"), "existing");
            host.RunCommand("Compare");
            await WaitFor(() => host.Idle && host.HasComparison && host.Rows.Count == 1);
            var before = Assert.Single(host.Rows);
            for (var i = 0; i < 25; i++)
                File.WriteAllText(Path.Combine(test.Target, $"scan{i:00}.txt"), "data");
            await RunRestore(vm, "Find");
            var confirm = InspectDialog(window, "RestorePlan", plan => Click(ById<Button>(plan, "ApproveRestore")));
            vm.Commands["Restore"].Execute(null);
            await confirm;
            await WaitFor(() => host.HasProgress && host.Commands["Pause"].CanExecute(null));
            host.RunCommand("Pause");
            await WaitFor(() => host.ProgressHeading == "Paused");
            Assert.False(vm.Commands["Find"].CanExecute(null));
            await RestoreLayout(window, 960, 620, 120, AppTheme.Light, "paused");
            host.RunCommand("Cancel");
            await WaitFor(() => vm.Idle);
            Assert.True(vm.RetryAvailable, vm.Message + vm.Details);
            var completed = vm.Report!.Results.Count(s => s == RunStatus.Completed);
            var retry = InspectDialog(window, "RestorePlan", plan =>
            {
                Assert.Contains($"Missing files to restore  {25 - completed}", ById<TextBlock>(plan, "PlanCounts").Text);
                Click(ById<Button>(plan, "ApproveRestore"));
            });
            await RunRestore(vm, "Retry");
            await retry;
            Assert.True(vm.Report.Successful, vm.Message + vm.Details);
            Assert.Equal(25, vm.Report.Plan.Operations.Length);
            Assert.Contains("25 files", vm.Details);
            Assert.Equal(25, Directory.GetFiles(test.Source).Length);
            Assert.Same(before, Assert.Single(host.Rows));
            Assert.True(host.Commands["Apply"].CanExecute(null));
        });

    [Fact]
    public Task Restore_handles_missing_original_overlap_and_manual_relocation_without_writing() =>
        Scenario(async test =>
        {
            var (saved, _) = PrepareWorkflow(test);
            Directory.Move(test.Source, test.Source + "-unavailable");
            var window = new RestoreWindow(test.Window, test.Model, test.Store) { ShowActivated = false, Opacity = 0 };
            window.Show();
            try
            {
                var vm = (RestoreViewModel)window.DataContext;
                vm.Profile = vm.Profiles[1];
                await WaitFor(() => vm.Idle);
                await RunRestore(vm, "Find");
                Assert.False(vm.Ready);
                Assert.False(Directory.Exists(saved.OriginalPath));
                Assert.NotEmpty(vm.Message);
                vm.Target = test.Target;
                await RunRestore(vm, "Find");
                Assert.False(vm.Commands["Restore"].CanExecute(null));
                Assert.NotEmpty(vm.Message);
                var other = Directory.CreateDirectory(Path.Combine(test.Root, "Another PC")).FullName;
                vm.Target = other;
                File.WriteAllText(Path.Combine(test.Target, "photo"), "a");
                Directory.CreateDirectory(Path.Combine(other, "photo"));
                await RunRestore(vm, "Find");
                Assert.True(vm.Ready, vm.Message);
                var item = Assert.Single(vm.Rows);
                Assert.True(item.Blocked && !item.ShowCheckbox);
                Assert.False(vm.Commands["Restore"].CanExecute(null));
                Assert.Equal(saved, test.Model.ActiveProfile);
                Directory.Move(Path.Combine(other, "photo"), Path.Combine(other, "kept"));
                window.Results.SelectedItem = item;
                await RunRestore(vm, "Rescan");
                Assert.True(vm.Ready && vm.Commands["Restore"].CanExecute(null), vm.Message);
                Assert.True(vm.Rows.Single(row => row.Name == "photo").Picked);
                Assert.False(vm.Rows.Single(row => row.Name == "kept").ShowCheckbox);
                Assert.False(Directory.Exists(saved.OriginalPath));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Restore_missing_profile_drive_does_not_use_a_hidden_or_fallback_source() => Scenario(async test =>
    {
        var (saved, _) = PrepareWorkflow(test);
        var binding = saved.Destination!;
        var absent = saved with
        {
            Id = Guid.NewGuid(), Name = "Unplugged drive",
            Destination = binding with { Volume = binding.Volume with { Serial = binding.Volume.Serial ^ 1 } }
        };
        test.Model.Profiles.Add(absent);
        var dialog = InspectDialogAsync(test.Window, "RestoreWindow", async window =>
        {
            var vm = Assert.IsType<RestoreViewModel>(window.DataContext);
            vm.Profile = vm.Profiles.Single(p => p.Saved == absent);
            await WaitFor(() => vm.Idle);
            Assert.NotEmpty(vm.Message);
            Assert.Empty(vm.Source);
            Assert.False(vm.Commands["Find"].CanExecute(null));
            vm.Target = Path.Combine(test.Root, "Proposed");
            Assert.False(vm.Commands["Create"].CanExecute(null));
            Assert.False(Directory.Exists(vm.Target));
            vm.Profile = vm.Profiles.Single(p => p.Saved == saved);
            await WaitFor(() => vm.Idle);
            Assert.Equal(test.Target, vm.Source);
            Assert.Equal(saved.OriginalPath, vm.Target);
        });
        test.Model.RunCommand("Restore");
        await dialog;
        Assert.Same(saved, test.Model.ActiveProfile);
    });

    [Fact]
    public Task Restore_insufficient_space_and_new_folder_use_deliberate_confirmation() => Scenario(async test =>
    {
        var fs = new WindowsFileSystem(test.Store.Recovery);
        var dialogs = new Dialogs(test.Window);
        var parent = fs.Identify(test.Source);
        var create = InspectDialog(test.Window, "NewRestoreFolder", dialog =>
        {
            var name = ById<TextBox>(dialog, "FolderName");
            var button = ById<Button>(dialog, "Create");
            Assert.False(button.IsDefault);
            name.Text = @"..\outside";
            Assert.False(button.IsEnabled);
            name.Text = "Recovered photos";
            Click(button);
        });
        var result = dialogs.NewRestoreFolder(parent);
        await create;
        Assert.Equal("Recovered photos", result);
        var source = fs.Identify(test.Target);
        var target = new RestoreLocations(test.Store, []).CreateFolder(source, parent, result!);
        File.WriteAllText(Path.Combine(test.Target, "example.txt"), "example");
        var session = new ComparisonService(fs).CompareRestore(source, target, RestoreMode.MissingOnly, null,
            new OperationControl(CancellationToken.None), new());
        var plan = PlanBuilder.Build(session, Guid.Empty, new(), 4096, availableBytes: 1);
        var review = InspectDialog(test.Window, "RestorePlan", dialog =>
        {
            Assert.False(ById<Button>(dialog, "ApproveRestore").IsEnabled);
            Assert.True(ById<TextBlock>(dialog, "InsufficientSpace").IsVisible);
            Assert.Equal(target.DisplayPath, ById<TextBox>(dialog, "PlanDestination").Text);
            Assert.Contains("1 B", ById<TextBlock>(dialog, "PlanSpace").Text);
            Click(ById<Button>(dialog, "Cancel"));
        });
        Assert.False(dialogs.ConfirmRestore(plan, session.Summarize(), "Test drive", false, false));
        await review;
        Assert.Empty(Directory.GetFileSystemEntries(target.DisplayPath));
    });

    [Fact]
    public Task Restore_visible_checkbox_is_independent_of_highlighting_and_stale_inputs() =>
        RestoreCase(async (test, window, vm) =>
        {
            File.WriteAllText(Path.Combine(test.Target, "first"), "one");
            File.WriteAllText(Path.Combine(test.Target, "second"), "two");
            await RunRestore(vm, "Find");
            Assert.Equal(2, vm.Rows.Length);
            window.Results.SelectedItem = vm.Rows[1];
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ContextIdle);
            var box = Assert.Single(DesktopLayoutTests.Descendants(window.Results).OfType<CheckBox>(),
                check => AutomationProperties.GetName(check) == "Restore first");
            Assert.True(box.IsChecked);
            var peer = new System.Windows.Automation.Peers.CheckBoxAutomationPeer(box);
            var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer;
            toggle.Toggle();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ContextIdle);
            await WaitFor(() => vm.Idle);
            Assert.False(box.IsChecked);
            Assert.False(vm.Rows[0].Picked);
            Assert.True(vm.Rows[1].Picked);
            Assert.Same(vm.Rows[1], window.Results.SelectedItem);
            await RunRestore(vm, "DryRun");
            Assert.Equal("second", Assert.Single(vm.Report!.Plan.Operations).RelativePath);
            vm.ReturnToResults();
            vm.Search = "second";
            vm.Target = test.Target;
            await Task.Delay(300);
            Assert.Empty(vm.Rows);
            Assert.False(vm.Commands["Restore"].CanExecute(null));
            Assert.False(vm.Commands["DryRun"].CanExecute(null));
        });

    [Fact]
    public Task Restore_review_requires_explicit_replacement_and_fresh_consent_after_input_changes() =>
        RestoreCase(async (test, window, vm) =>
        {
            vm.Mode = 1;
            foreach (var file in new[] { "north.txt", "south.txt" })
            {
                File.WriteAllText(Path.Combine(test.Target, file), "archive");
                var to = Path.Combine(test.Source, file);
                File.WriteAllText(to, "working");
                File.SetLastWriteTimeUtc(to, DateTime.UtcNow.AddMinutes(30));
            }
            await RunRestore(vm, "Find");
            Assert.True(vm.Ready, vm.Message);
            Assert.All(vm.Rows, r => { Assert.False(r.Picked); Assert.True(r.ShowReview); });
            Assert.False(vm.Commands["Restore"].CanExecute(null));
            var rows = vm.Rows;
            var keep = InspectDialog(window, "RestoreReview", plan =>
            {
                Assert.True(ById<Button>(plan, "Cancel").IsDefault);
                Assert.False(ById<Button>(plan, "Replace").IsDefault);
                Click(ById<Button>(plan, "Cancel"));
            });
            await RunRestore(vm, "ReviewRow", rows[0]);
            await keep;
            Assert.False(rows[0].Picked);
            window.Results.SelectAll();
            var accept = InspectDialogAsync(window, "RestoreReview", async plan =>
            {
                Assert.Equal(2, ById<DataGrid>(plan, "DialogList").Items.Count);
                await Task.Delay(350);
                CaptureRestoreDialog(plan, 96, "restore-files");
                Click(ById<Button>(plan, "Replace"));
            });
            await RunRestore(vm, "Review");
            await accept;
            Assert.All(rows, r => Assert.True(r.Picked));
            rows[1].Picked = false;
            await WaitFor(() => vm.Idle);
            Assert.False(rows[1].Entry.Approved);
            var confirm = InspectDialog(window, "RestorePlan", plan =>
            {
                var button = ById<Button>(plan, "ApproveRestore");
                Assert.False(button.IsEnabled || button.IsDefault);
                ById<CheckBox>(plan, "ConfirmReplacements").IsChecked = true;
                Click(button);
            });
            await RunRestore(vm, "Restore");
            await confirm;
            Assert.True(vm.Report?.Successful, vm.Message + vm.Details);
            Assert.Equal(1, vm.Report!.Plan.Summary.Replacements);
            Assert.Equal("archive", File.ReadAllText(Path.Combine(test.Source, "north.txt")));
            Assert.Equal("working", File.ReadAllText(Path.Combine(test.Source, "south.txt")));
            vm.Mode = 0;
            Assert.False(vm.HasResults || vm.Finished);
            await RunRestore(vm, "Find");
            await RunRestore(vm, "ReviewRow", rows[1]);
            Assert.False(vm.Commands["Restore"].CanExecute(null));
        });
}
