using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

// WPF allows one Application per process. Each test still gets its own window, folders and store.
public sealed class DesktopApplication : IAsyncLifetime
{
    private readonly TaskCompletionSource<CopyKeel.App.App> ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? dispatcherFailure;
    internal TestDesktop Surface { get; } = TestDesktop.Create();

    public async Task InitializeAsync()
    {
        Surface.Start(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    var app = new CopyKeel.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    // Finish startup before loading the XAML that sets StartupUri. Never open the default LocalState.
                    await dispatcher.InvokeAsync(app.InitializeComponent, DispatcherPriority.Loaded);
                    ready.SetResult(app);
                }
                catch (Exception failure)
                {
                    ready.SetException(failure);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        }, failure =>
        {
            if (!ready.TrySetException(failure)) dispatcherFailure = failure;
        });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    internal async Task Run(Func<CopyKeel.App.App, Task> action)
    {
        var app = await ready.Task;
        await app.Dispatcher.InvokeAsync(() => action(app)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(45));
    }

    public async Task DisposeAsync()
    {
        if (ready.Task.IsCompletedSuccessfully)
        {
            var app = await ready.Task;
            app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        }
        Surface.Join();
        Surface.Dispose();
        if (dispatcherFailure is not null)
            throw new InvalidOperationException("The WPF test dispatcher failed.", dispatcherFailure);
    }
}

public sealed partial class DesktopTests(DesktopApplication desktop) : IClassFixture<DesktopApplication>
{
    [Fact]
    public Task Main_window_and_modal_dialog_stay_on_the_private_desktop() => Scenario(async test =>
    {
        Assert.True(desktop.Surface.Contains(test.Window));
        var inspect = InspectDialog(test.Window, "Settings", dialog =>
            Assert.True(desktop.Surface.Contains(dialog)));
        test.Model.RunCommand("Settings");
        await inspect;
    });

    [Fact] public Task Layout_scrolls_and_resizes() => Scenario(test => DesktopLayoutTests.Run(
        (CopyKeel.App.App)Application.Current, test.Window, test.Model));
    [Fact] public Task Setup_reflects_the_profile_depth_and_mode() => Scenario(ProfileAndDepth);
    [Fact] public Task Settings_validate_apply_and_cancel() => Scenario(Settings);
    [Fact] public Task Changing_folders_preserves_the_profile() => Scenario(ManualSelection);
    [Fact] public Task Comparison_dry_run_and_stale_rows() => Scenario(ComparisonAndSelection);
    [Fact] public Task Explorer_fallbacks_and_link_choices() => Scenario(ExplorerAndConflicts);
    [Fact] public Task Fresh_backup_allows_correcting_paths() => Scenario(FreshBackup);
    [Fact] public Task Review_shows_conflicts_space_and_version_targets() => Scenario(ReviewAndVersions);
    [Fact] public Task Analysis_and_recovery_require_explicit_choices() => Scenario(AnalysisAndRecovery);

    private Task Scenario(Func<DesktopCase, Task> scenario) => desktop.Run(app => RunWindow(app, scenario));

    private sealed record DesktopCase(MainWindow Window, MainViewModel Model, string Root,
        LocalState Store, List<(string Path, bool SelectFile)> Launches)
    {
        public string Source => Path.Combine(Root, "Original");
        public string Target => Path.Combine(Root, "Backup");
    }

    private static async Task RunWindow(CopyKeel.App.App app, Func<DesktopCase, Task> scenario)
    {
        var root = Directory.CreateTempSubdirectory("CopyKeel-ui-").FullName;
        try
        {
            var store = new LocalState(Path.Combine(root, "State"));
            var launches = new List<(string Path, bool SelectFile)>();
            var window = new MainWindow(store, (path, selectFile) => launches.Add((path, selectFile)))
            {
                ShowActivated = false, ShowInTaskbar = false, Opacity = 0
            };
            var model = Assert.IsType<MainViewModel>(window.DataContext);
            var test = new DesktopCase(window, model, root, store, launches);
            Directory.CreateDirectory(test.Source);
            Directory.CreateDirectory(test.Target);
            app.MainWindow = window;
            window.Show();
            try
            {
                await WaitFor(() => model.Idle && !model.HasProgress);
                Assert.Same(window, Assert.Single(app.Windows.OfType<MainWindow>()));
                await scenario(test);
                await WaitFor(() => model.Idle);
            }
            finally
            {
                if (window.IsVisible)
                    window.Close();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task WaitFor(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string? description = null)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(12), $"Timed out waiting for {description}");
            await Task.Delay(25);
        }
    }

    private static T ById<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Elements<T>(root), control => AutomationProperties.GetAutomationId(control) == id);

    private static IEnumerable<T> Elements<T>(DependencyObject root) where T : FrameworkElement
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T element)
                yield return element;
            foreach (var descendant in Elements<T>(child))
                yield return descendant;
        }
    }

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled, $"Disabled button {AutomationProperties.GetAutomationId(button)}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static Task InspectDialog(Window owner, string id, Action<Window> inspect) =>
        InspectDialogAsync(owner, id, dialog =>
        {
            inspect(dialog);
            return Task.CompletedTask;
        });

    private static async Task InspectDialogAsync(Window owner, string id, Func<Window, Task> inspect)
    {
        Window? observed = null;
        await WaitFor(() => (observed = Application.Current.Windows.OfType<Window>().FirstOrDefault(window =>
            window.Owner == owner && window.IsVisible && AutomationProperties.GetAutomationId(window) == id)) is not null);
        var dialog = observed!;
        try
        {
            dialog.UpdateLayout();
            await inspect(dialog);
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
        }
    }

    private static async Task ProfileAndDepth(DesktopCase test)
    {
        var window = test.Window;
        var model = test.Model;
        var dispatcher = window.Dispatcher;
        var profiles = Assert.IsType<ComboBox>(window.FindName("ProfileBox"));
        var placeholder = Assert.IsType<TextBlock>(window.FindName("ProfilePlaceholder"));
        var depth = Assert.IsType<ComboBox>(window.FindName("DepthBox"));
        var modes = Assert.IsType<ComboBox>(window.FindName("ModeBox"));
        var explanation = Assert.IsType<TextBlock>(window.FindName("ModeExplanation"));
        var banner = Assert.IsType<Border>(window.FindName("ComparisonStatusBanner"));
        Assert.Equal(Visibility.Collapsed, banner.Visibility);
        Assert.False(profiles.IsEnabled);
        Assert.False(string.IsNullOrWhiteSpace(placeholder.Text));
        Assert.Equal(System.Windows.Visibility.Visible, placeholder.Visibility);
        Assert.Equal("Unlimited", Assert.IsType<DepthChoice>(depth.SelectedItem).Label);
        Assert.Null(new ComparisonOptions().Depth);
        Assert.Equal(ComparisonMode.Fast, model.Mode);
        Assert.Contains("Restore from backup", model.ComparisonEmptyHelp);
        Assert.DoesNotContain("exclusion", model.OptionsText);
        foreach (var choice in model.Modes)
        {
            modes.SetCurrentValue(ComboBox.SelectedValueProperty, choice.Value);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Assert.Equal(choice.Value, model.Mode);
            Assert.Equal(choice.Description, explanation.Text);
        }

        var saved = new Profile
        {
            Name = "Depth-limited backup",
            Comparison = new() { Depth = 2, ExcludeHidden = true, ExcludeSystem = true, Exclusions = ["*.tmp"] }
        };
        model.Profiles.Add(saved);
        model.ActiveProfile = saved;
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        Assert.True(profiles.IsEnabled);
        Assert.Same(saved, profiles.SelectedItem);
        Assert.Equal(System.Windows.Visibility.Collapsed, placeholder.Visibility);
        Assert.Equal(2, Assert.IsType<DepthChoice>(depth.SelectedItem).Depth);
        Assert.Contains("hidden and system", model.OptionsText);
        Assert.Contains("1 exclusion rule", model.OptionsText);
        Assert.DoesNotContain("1 exclusion rules", model.OptionsText);
    }

    private static async Task ManualSelection(DesktopCase test)
    {
        var (window, model, root, store, _) = test;
        string source = test.Source, target = test.Target;
        File.WriteAllText(Path.Combine(source, "ui-test.txt"), "UI-backed test");
        var disk = new WindowsFileSystem();
        var bound = new Profile
        {
            Name = "Saved folder pair", OriginalPath = disk.Identify(source).DisplayPath,
            Destination = disk.Identify(target).Binding, Copy = new() { PreserveVersions = true }
        };
        store.SaveProfiles([bound]);
        model.Profiles.Add(bound);
        model.ActiveProfile = bound;
        var otherSource = Directory.CreateDirectory(Path.Combine(root, "OtherOriginal")).FullName;
        var otherTarget = Directory.CreateDirectory(Path.Combine(root, "OtherBackup")).FullName;
        File.WriteAllText(Path.Combine(otherSource, "other.txt"), "different folder pair");
        model.OriginalPath = otherSource;
        model.BackupPath = otherTarget;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Any(row => row.Name == "other.txt"));
        Assert.Null(model.ActiveProfile);
        Assert.Equal(bound, Assert.Single(model.Profiles));
        var persisted = Assert.Single(store.LoadProfiles().Value);
        Assert.Equal(bound.Id, persisted.Id);
        Assert.Equal(bound.Name, persisted.Name);
        Assert.Equal(bound.OriginalPath, persisted.OriginalPath);
        Assert.Equal(bound.Destination, persisted.Destination);
        Assert.Equal(bound.Copy, persisted.Copy);
        Assert.Equal(bound.LastCompared, persisted.LastCompared);
        Assert.Equal(bound.LastSynchronized, persisted.LastSynchronized);
        Assert.False(model.IsModified);
        model.ActiveProfile = bound;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Any(row => row.Name == "ui-test.txt"));
        Assert.Equal(bound.Id, model.ActiveProfile?.Id);
    }

    private static async Task ComparisonAndSelection(DesktopCase test)
    {
        var (window, model, root, _, _) = test;
        string source = test.Source, target = test.Target;
        File.WriteAllText(Path.Combine(source, "ui-test.txt"), "UI-backed test");
        var banner = Assert.IsType<Border>(window.FindName("ComparisonStatusBanner"));
        var app = Application.Current;
        model.OriginalPath = source;
        model.BackupPath = target;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Count == 1 && model.Banner?.Tone == ComparisonTone.Yellow);
        Assert.Equal(Visibility.Visible, banner.Visibility);
        Assert.Same(app.Resources["ComparisonYellowSurface"], banner.Background);
        Assert.Equal("ui-test.txt", Assert.Single(model.Rows).Name);
        Assert.True(model.Commands["Apply"].CanExecute(null));
        var first = Assert.Single(model.Rows);
        var settings = InspectDialog(window, "Settings", dialog => Click(ById<Button>(dialog, "Save")));
        model.RunCommand("Settings");
        await settings;
        await WaitFor(() => model.Idle);
        Assert.Equal(first.Session, Assert.Single(model.Rows).Session);
        var exclusions = InspectDialog(window, "Exclusions", dialog => Click(ById<Button>(dialog, "SaveRules")));
        model.RunCommand("Exclusions");
        await exclusions;
        Assert.Equal(first.Session, Assert.Single(model.Rows).Session);

        model.RunCommand("DryRun");
        await WaitFor(() => model.Idle && model.ResultTab == 1);
        Assert.Empty(model.Issues);
        Assert.False(model.CanRetry);
        Assert.False(Assert.IsType<TextBox>(window.FindName("SearchBox")).IsVisible);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));

        var stale = Assert.Single(model.Rows);
        File.Delete(Path.Combine(source, "ui-test.txt"));
        model.ResultTab = 0;
        model.Highlight([stale]);
        model.RunCommand("Rescan");
        await WaitFor(() => model.Idle && model.Rows.Count == 0);
        File.WriteAllText(Path.Combine(source, "replacement.txt"), "replacement");
        File.WriteAllText(Path.Combine(source, "another.txt"), "another");
        model.Highlight([]);
        Assert.False(model.Commands["Rescan"].CanExecute(null));
        model.Search = "obsolete";
        model.RunCommand("Compare");
        model.Search = "any unneeded name";
        model.Search = "replacement";
        await WaitFor(() => model.Idle && model.Rows.Count == 1 &&
            model.Rows[0].Name == "replacement.txt");

        stale.Picked = false;
        await Task.Delay(100);
        Assert.True(Assert.Single(model.Rows).Picked);
        var current = Assert.Single(model.Rows);
        current.Picked = false;
        await WaitFor(() => model.Idle && model.Rows.Count == 1 && model.Rows[0].Picked == false);
        model.Rows[0].Picked = true;
        await WaitFor(() => model.Idle && model.Rows.Count == 1 && model.Rows[0].Picked == true);

        foreach (var file in Directory.GetFiles(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(file));
            File.Copy(file, destination);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
        }
        File.WriteAllText(Path.Combine(target, "backup-only.txt"), "keep this file");
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Banner?.Tone == ComparisonTone.Green);
        Assert.Same(app.Resources["ComparisonGreenSurface"], banner.Background);
        model.OriginalPath = Path.Combine(root, "Missing");
        Assert.Null(model.Banner);
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Banner?.Tone == ComparisonTone.Red);
        Assert.Same(app.Resources["ComparisonRedSurface"], banner.Background);
    }

    private static async Task ExplorerAndConflicts(DesktopCase test)
    {
        var (window, model, root, _, launches) = test;
        var disk = new WindowsFileSystem();
        var explorerSource = Path.Combine(root, "Explorer original");
        var explorerTarget = Path.Combine(root, "Explorer backup");
        var relativeFile = Path.Combine("New folder", "Photos", "image, café.txt");
        var originalFile = Path.Combine(explorerSource, relativeFile);
        var backupFile = Path.Combine(explorerTarget, relativeFile);
        var existingParent = Path.Combine(explorerTarget, "New folder");
        Directory.CreateDirectory(Path.GetDirectoryName(originalFile)!);
        Directory.CreateDirectory(existingParent);
        File.WriteAllText(originalFile, "Explorer selection");

        model.OriginalPath = explorerSource;
        model.BackupPath = explorerTarget;
        model.Search = "";
        model.Flat = true;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Any(row => row.Name == Path.GetFileName(originalFile)));
        model.Highlight([Assert.Single(model.Rows, row => row.Name == Path.GetFileName(originalFile))]);
        Assert.Equal(new ExplorerTarget(originalFile, true), model.GetExplorerTarget(backup: false));
        Assert.Equal(new ExplorerTarget(existingParent, false, ExplorerEntry.Missing), model.GetExplorerTarget(backup: true));

        Directory.Delete(existingParent);
        Assert.Equal(new ExplorerTarget(explorerTarget, false, ExplorerEntry.Missing), model.GetExplorerTarget(backup: true));
        Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
        File.Copy(originalFile, backupFile);
        Assert.Equal(new ExplorerTarget(backupFile, true), model.GetExplorerTarget(backup: true));

        File.Delete(originalFile);
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Banner?.Tone == ComparisonTone.Green);
        model.Highlight([Assert.Single(model.Rows, row => row.Name == Path.GetFileName(backupFile))]);
        var originalParent = Path.GetDirectoryName(originalFile)!;
        Assert.Equal(new ExplorerTarget(originalParent, false, ExplorerEntry.Missing), model.GetExplorerTarget(backup: false));
        Directory.Delete(originalParent);
        Directory.Delete(Path.GetDirectoryName(originalParent)!);
        Assert.Equal(new ExplorerTarget(explorerSource, false, ExplorerEntry.Missing), model.GetExplorerTarget(backup: false));
        Assert.Equal(new ExplorerTarget(backupFile, true), model.GetExplorerTarget(backup: true));

        var outside = Directory.CreateDirectory(Path.Combine(root, "Outside comparison")).FullName;
        var originalLink = Path.Combine(explorerSource, "blocked");
        var backupBlocked = Directory.CreateDirectory(Path.Combine(explorerTarget, "blocked"));
        using var identity = WindowsIdentity.GetCurrent();
        var denied = backupBlocked.GetAccessControl(AccessControlSections.Access);
        var denial = new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        denied.AddAccessRule(denial);
        var junction = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", originalLink, outside })
            junction.ArgumentList.Add(argument);
        using var created = Process.Start(junction)!;
        var junctionOutput = await created.StandardOutput.ReadToEndAsync();
        await created.WaitForExitAsync();
        Assert.True(created.ExitCode == 0, junctionOutput);
        try
        {
            backupBlocked.SetAccessControl(denied);
            File.WriteAllText(Path.Combine(explorerSource, "ordinary.txt"), "still eligible");
            model.RunCommand("Compare");
            await WaitFor(() => model.Idle && model.Banner?.HasReviewItems == true);
            model.RunCommand("ShowIssues");
            await WaitFor(() => model.Idle && model.Rows.Count == 1 && model.Rows[0].Name == "blocked");
            var blocked = Assert.Single(model.Rows);
            model.Highlight([blocked]);
            Assert.True(model.HasHighlightedIssue);
            Assert.False(string.IsNullOrWhiteSpace(blocked.Detail));
            Assert.False(blocked.CanPick);
            Assert.False(blocked.ShowCheckbox);
            Assert.True(blocked.NeedsReview);
            Assert.True(model.Commands["Apply"].CanExecute(null));

            model.RunCommand("OriginalExplorer");
            await WaitFor(() => launches.Count > 0);
            Assert.Equal((explorerSource, false), Assert.Single(launches));
            Assert.False(string.IsNullOrWhiteSpace(model.Status));
            launches.Clear();
            model.RunCommand("BackupExplorer");
            await WaitFor(() => launches.Count > 0);
            Assert.Equal((explorerTarget, false), Assert.Single(launches));
            Assert.False(string.IsNullOrWhiteSpace(model.Status));

            var inspectReview = InspectDialogAsync(window, "ReviewItem", async review =>
            {
                Assert.False(string.IsNullOrWhiteSpace(ById<TextBlock>(review, "ReviewAdvice").Text));
                launches.Clear();
                var backup = ById<Button>(review, "ShowBackup");
                Click(backup);
                await WaitFor(() => launches.Count > 0 && backup.IsEnabled);
                Assert.Equal((explorerTarget, false), Assert.Single(launches));
                Assert.False(string.IsNullOrWhiteSpace(ById<TextBlock>(review, "ExplorerFeedback").Text));
                Assert.True(ById<Button>(review, "ExcludePath").IsEnabled);
                Assert.DoesNotContain(Elements<Button>(review), button => AutomationProperties.GetAutomationId(button) == "SelectOriginal");
            });
            model.Highlight([]);
            model.RunCommand("ReviewRow", blocked);
            await inspectReview;
        }
        finally
        {
            denied.RemoveAccessRuleSpecific(denial);
            backupBlocked.SetAccessControl(denied);
            Directory.Delete(originalLink);
        }

        SymbolicLinkTests.GiveLink(disk.Identify(explorerSource), "blocked", SymbolicLinkStamp.WindowsTag, "lib", directory: true);
        model.Filter = model.Filters.Single(filter => filter.Status is null && !filter.NeedsAttentionOnly);
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Any(row => row.Entry.KeepsBoth));
        var keep = Assert.Single(model.Rows, row => row.Entry.KeepsBoth);
        Assert.Equal("Link", keep.OriginalSize);
        Assert.True(keep.Picked);
        Assert.False(keep.CanExpand);
        Assert.False(keep.NeedsReview);
        var linkSession = new ComparisonService(disk).Compare(disk.Identify(explorerSource), disk.Identify(explorerTarget),
            new(), new(CancellationToken.None), new());
        var linkPlan = PlanBuilder.Build(linkSession, Guid.NewGuid(), new(), 4096,
            availableBytes: disk.Details(linkSession.Backup).AvailableBytes);
        await LinkChoices(window, linkPlan);
        Assert.Null(new DirectoryInfo(backupBlocked.FullName).LinkTarget);
    }
}
