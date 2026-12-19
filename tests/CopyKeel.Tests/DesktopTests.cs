using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class DesktopTests
{
    [Fact]
    public async Task Wpf_window_loads_and_connected_compare_and_dry_run_produce_real_results()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                var root = Path.Combine(Path.GetTempPath(), $"CopyKeel-ui-{Guid.NewGuid():N}");
                try
                {
                    var source = Path.Combine(root, "Original");
                    var target = Path.Combine(root, "Backup");
                    Directory.CreateDirectory(source);
                    Directory.CreateDirectory(target);
                    File.WriteAllText(Path.Combine(source, "ui-test.txt"), "UI-backed test");
                    var app = new CopyKeel.App.App();
                    app.InitializeComponent();
                    app.ApplyTheme(AppTheme.Dark);
                    var store = new LocalState(Path.Combine(root, "State"));
                    var launches = new List<(string Path, bool SelectFile)>();
                    var window = new MainWindow(store, (path, selectFile) => launches.Add((path, selectFile)))
                    {
                        ShowActivated = false,
                        ShowInTaskbar = false,
                        Opacity = 0,
                    };
                    var model = Assert.IsType<MainViewModel>(window.DataContext);
                    var profiles = Assert.IsType<ComboBox>(window.FindName("ProfileBox"));
                    var placeholder = Assert.IsType<TextBlock>(window.FindName("ProfilePlaceholder"));
                    var depth = Assert.IsType<ComboBox>(window.FindName("DepthBox"));
                    var modes = Assert.IsType<ComboBox>(window.FindName("ModeBox"));
                    var explanation = Assert.IsType<TextBlock>(window.FindName("ModeExplanation"));
                    var banner = Assert.IsType<Border>(window.FindName("ComparisonStatusBanner"));
                    var bannerTitle = Assert.IsType<TextBlock>(window.FindName("ComparisonStatusTitle"));
                    window.Show();
                    await WaitFor(() => model.Idle && !model.HasProgress);
                    await AssertComparisonColumnsScroll(window);

                    Assert.Equal(Visibility.Collapsed, banner.Visibility);
                    Assert.False(profiles.IsEnabled);
                    Assert.Equal("No saved profiles", placeholder.Text);
                    Assert.Equal(System.Windows.Visibility.Visible, placeholder.Visibility);
                    Assert.Equal("Unlimited", Assert.IsType<DepthChoice>(depth.SelectedItem).Label);
                    Assert.Null(new ComparisonOptions().Depth);
                    Assert.Equal(ComparisonMode.Fast, model.Mode);
                    foreach (var choice in model.Modes)
                    {
                        modes.SetCurrentValue(ComboBox.SelectedValueProperty, choice.Value);
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                        Assert.Equal(choice.Value, model.Mode);
                        Assert.Equal(choice.Description, explanation.Text);
                    }

                    var saved = new Profile { Name = "Depth-limited backup", Comparison = new() { Depth = 2 } };
                    model.Profiles.Add(saved);
                    model.ActiveProfile = saved;
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                    Assert.True(profiles.IsEnabled);
                    Assert.Same(saved, profiles.SelectedItem);
                    Assert.Equal(System.Windows.Visibility.Collapsed, placeholder.Visibility);
                    Assert.Equal(2, Assert.IsType<DepthChoice>(depth.SelectedItem).Depth);
                    model.ActiveProfile = null;
                    model.Profiles.Clear();

                    var checkSettings = dispatcher.InvokeAsync(async () =>
                    {
                        var dialog = Assert.Single(app.Windows.OfType<Window>(), candidate => candidate.Owner == window);
                        try
                        {
                            Assert.Equal("Settings", dialog.Title);
                            dialog.SizeToContent = SizeToContent.Manual;
                            dialog.Height = 380;
                            dialog.UpdateLayout();
                            var layout = Assert.IsType<DockPanel>(dialog.Content);
                            var scroll = Assert.Single(layout.Children.OfType<ScrollViewer>());
                            var form = Assert.IsType<StackPanel>(scroll.Content);
                            var footer = Assert.Single(layout.Children.OfType<StackPanel>());
                            var settingsControls = form.Children.OfType<Control>()
                                .Where(control => control is ComboBox or TextBox or CheckBox).ToArray();
                            Assert.Equal(11, settingsControls.Length);
                            Assert.All(settingsControls, control =>
                            {
                                var explanation = Assert.IsType<TextBlock>(form.Children[form.Children.IndexOf(control) + 1]);
                                Assert.False(string.IsNullOrWhiteSpace(explanation.Text));
                                Assert.Equal(explanation.Text, AutomationProperties.GetHelpText(control));
                            });
                            Assert.True(scroll.ScrollableHeight > 0);
                            scroll.ScrollToBottom();
                            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                            Assert.Equal(scroll.ScrollableHeight, scroll.VerticalOffset, precision: 2);
                            var versions = Assert.Single(form.Children.OfType<CheckBox>(), box =>
                                Equals(box.Content, "Preserve previous backup versions"));
                            var checkboxBottom = versions.TranslatePoint(new Point(0, versions.ActualHeight), scroll).Y;
                            Assert.InRange(checkboxBottom, 0, scroll.ActualHeight);
                            var lastExplanation = Assert.IsType<TextBlock>(form.Children[^1]);
                            var explanationBottom = lastExplanation.TranslatePoint(new Point(0, lastExplanation.ActualHeight), scroll).Y;
                            Assert.InRange(explanationBottom, 0, scroll.ActualHeight);

                            var pageSize = form.Children.OfType<TextBox>().First();
                            var apply = Assert.Single(footer.Children.OfType<Button>(), button => Equals(button.Content, "Apply"));
                            pageSize.Text = "250";
                            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Assert.True(dialog.IsVisible);
                            Assert.Equal(250, model.Settings.PageSize);
                            Assert.Equal(250, store.LoadSettings().Value.PageSize);

                            pageSize.Text = "400";
                            var cancel = Assert.Single(footer.Children.OfType<Button>(), button => Equals(button.Content, "Cancel"));
                            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        finally
                        {
                            if (dialog.IsVisible)
                                dialog.Close();
                        }
                    }, DispatcherPriority.ApplicationIdle);
                    model.RunCommand("Settings");
                    await checkSettings.Task.Unwrap();
                    Assert.Equal(250, model.Settings.PageSize);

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
                    Assert.Contains("Versions off", model.OptionsText);
                    model.ActiveProfile = bound;
                    model.RunCommand("Compare");
                    await WaitFor(() => model.Idle && model.Rows.Any(row => row.Name == "ui-test.txt"));
                    Assert.Equal(bound.Id, model.ActiveProfile?.Id);
                    model.ActiveProfile = null;
                    model.Profiles.Clear();

                    model.OriginalPath = source;
                    model.BackupPath = target;
                    model.RunCommand("Compare");
                    await WaitFor(() => model.Rows.Count == 1 && model.Status == "Comparison finished.");
                    Assert.Equal(Visibility.Visible, banner.Visibility);
                    Assert.Equal("Backup needed", bannerTitle.Text);
                    Assert.Same(app.Resources["ComparisonYellowSurface"], banner.Background);
                    Assert.Equal("ui-test.txt", Assert.Single(model.Rows).Name);
                    Assert.Contains("1 files", model.Selection, StringComparison.Ordinal);
                    await AssertComparisonLayout(window);
                    await AssertComparisonColumnsScroll(window);
                    await AssertFixedProgressArea(window);
                    model.RunCommand("DryRun");
                    await WaitFor(() => model.ReportSummary.Contains("1 validated", StringComparison.Ordinal));
                    Assert.Equal(1, model.ResultTab);
                    Assert.False(Assert.IsType<TextBox>(window.FindName("SearchBox")).IsVisible);
                    Assert.Empty(Directory.EnumerateFileSystemEntries(target));

                    var stale = Assert.Single(model.Rows);
                    File.Delete(Path.Combine(source, "ui-test.txt"));
                    model.ResultTab = 0;
                    model.Highlight([stale]);
                    model.Search = "obsolete";
                    model.RunCommand("Rescan");
                    await WaitFor(() => model.Idle && model.Rows.Count == 0);
                    File.WriteAllText(Path.Combine(source, "replacement.txt"), "replacement");
                    File.WriteAllText(Path.Combine(source, "another.txt"), "another");
                    model.Highlight([]);
                    model.Search = "another";
                    model.RunCommand("Rescan");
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
                    Assert.Equal("No backup needed", bannerTitle.Text);
                    Assert.Same(app.Resources["ComparisonGreenSurface"], banner.Background);
                    Assert.Contains("size and modification time", model.Banner!.Detail, StringComparison.Ordinal);

                    model.OriginalPath = Path.Combine(root, "Missing");
                    Assert.Null(model.Banner);
                    model.RunCommand("Compare");
                    await WaitFor(() => model.Idle && model.Banner?.Tone == ComparisonTone.Red);
                    Assert.Equal("Comparison failed", bannerTitle.Text);
                    Assert.Same(app.Resources["ComparisonRedSurface"], banner.Background);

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
                    var originalAccess = backupBlocked.GetAccessControl(AccessControlSections.Access);
                    using var identity = WindowsIdentity.GetCurrent();
                    var denied = backupBlocked.GetAccessControl(AccessControlSections.Access);
                    denied.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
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
                        await WaitFor(() => model.Idle && model.Banner?.Title == "Review needed");
                        model.RunCommand("ShowIssues");
                        await WaitFor(() => model.Idle && model.Rows.Count == 1 && model.Rows[0].Name == "blocked");
                        var blocked = Assert.Single(model.Rows);
                        model.Highlight([blocked]);
                        Assert.True(model.HasHighlightedIssue);
                        Assert.Contains("link or placeholder", blocked.Detail, StringComparison.Ordinal);
                        Assert.False(blocked.CanPick);
                        Assert.False(blocked.ShowCheckbox);
                        Assert.True(blocked.NeedsReview);
                        Assert.True(model.Commands["Apply"].CanExecute(null));

                        model.RunCommand("OriginalExplorer");
                        Assert.Equal((explorerSource, false), Assert.Single(launches));
                        Assert.Contains("link or placeholder", model.Status, StringComparison.Ordinal);
                        launches.Clear();
                        model.RunCommand("BackupExplorer");
                        Assert.Equal((explorerTarget, false), Assert.Single(launches));
                        Assert.Contains("denied access", model.Status, StringComparison.Ordinal);

                        var inspectReview = dispatcher.InvokeAsync(() =>
                        {
                            var review = Assert.Single(app.Windows.OfType<Window>(), item => item.Owner == window);
                            try
                            {
                                Assert.StartsWith("Review comparison item", review.Title, StringComparison.Ordinal);
                                var layout = Assert.IsType<DockPanel>(review.Content);
                                var body = Assert.IsType<StackPanel>(Assert.Single(layout.Children.OfType<ScrollViewer>()).Content);
                                Assert.Contains(body.Children.OfType<TextBlock>(), text => text.Text.Contains("download it", StringComparison.Ordinal));
                                var controls = Assert.Single(body.Children.OfType<WrapPanel>());
                                var show = Assert.Single(controls.Children.OfType<Button>(), button => Equals(button.Content, "Show backup in Explorer"));
                                launches.Clear();
                                show.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                Assert.Equal((explorerTarget, false), Assert.Single(launches));
                                Assert.Contains(body.Children.OfType<TextBlock>(), text => text.Text.Contains("denied access", StringComparison.Ordinal));
                                var actions = Assert.Single(layout.Children.OfType<StackPanel>());
                                Assert.Contains(actions.Children.OfType<Button>(), button => Equals(button.Content, "Exclude this path…"));
                                Assert.DoesNotContain(actions.Children.OfType<Button>(), button => Equals(button.Content, "Select original for backup"));
                            }
                            finally
                            {
                                review.Close();
                            }
                        }, DispatcherPriority.ApplicationIdle);
                        model.Highlight([]);
                        model.RunCommand("ReviewRow", blocked);
                        await inspectReview;
                    }
                    finally
                    {
                        backupBlocked.SetAccessControl(originalAccess);
                        Directory.Delete(originalLink);
                    }

                    SymbolicLinkTests.GiveLink(disk.Identify(explorerSource), "blocked", SymbolicLinkStamp.WindowsTag, "lib", directory: true);
                    model.Filter = model.Filters[0];
                    model.RunCommand("Compare");
                    await WaitFor(() => model.Idle && model.Rows.Any(row => row.Action == "Resolve link"));
                    var keep = Assert.Single(model.Rows, row => row.Action == "Resolve link");
                    Assert.Equal("Link", keep.OriginalSize);
                    Assert.True(keep.Picked);
                    Assert.False(keep.CanExpand);
                    Assert.False(keep.NeedsReview);
                    var linkSession = new ComparisonService(disk).Compare(disk.Identify(explorerSource), disk.Identify(explorerTarget),
                        new(), new(CancellationToken.None), new());
                    var linkPlan = PlanBuilder.Build(linkSession, Guid.NewGuid(), new(), 4096);
                    var inspectPlan = dispatcher.InvokeAsync(() =>
                    {
                        var approval = Assert.Single(app.Windows.OfType<Window>(), candidate => candidate.Owner == window);
                        try
                        {
                            var layout = Assert.IsType<DockPanel>(approval.Content);
                            var body = Assert.IsType<StackPanel>(Assert.Single(layout.Children.OfType<ScrollViewer>()).Content);
                            var names = Assert.Single(body.Children.OfType<ListBox>());
                            Assert.Contains("blocked  →  blocked (saved ", Assert.IsType<string>(Assert.Single(names.Items.Cast<object>())));
                            var buttons = Assert.Single(layout.Children.OfType<StackPanel>());
                            Assert.Contains(buttons.Children.OfType<Button>(), button =>
                                Equals(button.Content, "Keep both and apply changes") && !button.IsDefault);
                            Assert.Contains(buttons.Children.OfType<Button>(), button =>
                                Equals(button.Content, "Replace links and delete old items…") && !button.IsDefault);
                        }
                        finally
                        {
                            approval.Close();
                        }
                    }, DispatcherPriority.ApplicationIdle);
                    Assert.False(new Dialogs(window).ConfirmPlan(linkPlan, out _));
                    await inspectPlan;
                    Assert.Null(new DirectoryInfo(backupBlocked.FullName).LinkTarget);

                    var approveRemoval = dispatcher.InvokeAsync(async () =>
                    {
                        var approval = Assert.Single(app.Windows.OfType<Window>(), candidate => candidate.Owner == window);
                        var clickConfirm = dispatcher.InvokeAsync(() =>
                        {
                            var confirm = Assert.Single(app.Windows.OfType<Window>(), candidate =>
                                candidate.Title.StartsWith("Permanently delete existing backup items", StringComparison.Ordinal));
                            var footer = Assert.Single(Assert.IsType<DockPanel>(confirm.Content).Children.OfType<StackPanel>());
                            var delete = Assert.Single(footer.Children.OfType<Button>(), button =>
                                Equals(button.Content, "Delete old items and apply changes"));
                            Assert.False(delete.IsDefault);
                            delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }, DispatcherPriority.ApplicationIdle);
                        var footer = Assert.Single(Assert.IsType<DockPanel>(approval.Content).Children.OfType<StackPanel>());
                        Assert.Single(footer.Children.OfType<Button>(), button =>
                            Equals(button.Content, "Replace links and delete old items…")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await clickConfirm;
                    }, DispatcherPriority.ApplicationIdle);
                    Assert.True(new Dialogs(window).ConfirmPlan(linkPlan, out var removePlan));
                    await approveRemoval.Task.Unwrap();
                    Assert.True(Assert.Single(removePlan.Operations, operation => operation.Keep is not null).Keep!.RemoveAfterInstall);
                    Assert.Null(new DirectoryInfo(backupBlocked.FullName).LinkTarget);

                    var freshSource = Directory.CreateDirectory(Path.Combine(root, "FreshSource")).FullName;
                    var freshTarget = Directory.CreateDirectory(Path.Combine(root, "FreshTarget")).FullName;
                    var freshFile = Path.Combine(freshSource, "fresh.txt");
                    File.WriteAllText(freshFile, "fresh copy");
                    var chooseFresh = dispatcher.InvokeAsync(() =>
                    {
                        var dialog = Assert.Single(app.Windows.OfType<Window>(), candidate =>
                            candidate.Title.StartsWith("Fresh backup", StringComparison.Ordinal));
                        var layout = Assert.IsType<DockPanel>(dialog.Content);
                        var body = Assert.IsType<StackPanel>(Assert.Single(layout.Children.OfType<ScrollViewer>()).Content);
                        var fields = body.Children.OfType<TextBox>().ToArray();
                        Assert.Equal(2, fields.Length);
                        fields[0].Text = freshFile;
                        fields[1].Text = freshTarget;
                        var footer = Assert.Single(layout.Children.OfType<StackPanel>());
                        Assert.Single(footer.Children.OfType<Button>(), button =>
                            Equals(button.Content, "Prepare backup")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }, DispatcherPriority.ApplicationIdle);
                    model.RunCommand("FreshBackup");
                    await chooseFresh;
                    await WaitFor(() => app.Windows.OfType<Window>().Any(candidate =>
                        candidate.Title.StartsWith("Approve fresh backup", StringComparison.Ordinal)));
                    var freshApproval = Assert.Single(app.Windows.OfType<Window>(), candidate =>
                        candidate.Title.StartsWith("Approve fresh backup", StringComparison.Ordinal));
                    var freshFooter = Assert.Single(Assert.IsType<DockPanel>(freshApproval.Content).Children.OfType<StackPanel>());
                    Assert.Single(freshFooter.Children.OfType<Button>(), button =>
                        Equals(button.Content, "Create backup")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitFor(() => model.Idle && File.Exists(Path.Combine(freshTarget, "fresh.txt")));
                    Assert.Equal("fresh copy", File.ReadAllText(Path.Combine(freshTarget, "fresh.txt")));

                    app.ApplyTheme(AppTheme.Light);
                    window.Close();
                    complete.TrySetResult();
                }
                catch (Exception failure)
                {
                    complete.TrySetException(failure);
                }
                finally
                {
                    if (Directory.Exists(root))
                        Directory.Delete(root, recursive: true);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(20));

        static async Task WaitFor(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!condition())
                await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task AssertComparisonColumnsScroll(MainWindow window)
    {
        var table = Assert.IsType<DataGrid>(window.FindName("ResultGrid"));
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var scroll = Assert.Single(Descendants(table).OfType<ScrollViewer>());
        Assert.True(scroll.ScrollableWidth > 0,
            $"Rows: {table.Items.Count}, extent: {scroll.ExtentWidth}, viewport: {scroll.ViewportWidth}, visibility: {scroll.ComputedHorizontalScrollBarVisibility}.");
        var scrollbar = Assert.Single(Descendants(scroll).OfType<ScrollBar>(), bar => bar.Orientation == Orientation.Horizontal);
        Assert.True(scrollbar.IsVisible);
        Assert.True(scrollbar.IsEnabled && scrollbar.ActualHeight > 0);

        scroll.ScrollToRightEnd();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        Assert.InRange(scroll.HorizontalOffset, scroll.ScrollableWidth - 1, scroll.ScrollableWidth);
        var lastColumn = table.Columns.Last();
        var header = Assert.Single(Descendants(table).OfType<DataGridColumnHeader>(), item => item.Column == lastColumn);
        var headerRight = header.TranslatePoint(new Point(header.ActualWidth, 0), table).X;
        Assert.InRange(headerRight, header.ActualWidth, table.ActualWidth + 1);

        if (!table.HasItems)
        {
            var extraColumns = table.Columns.Skip(5).ToArray();
            foreach (var column in extraColumns)
                column.Visibility = Visibility.Collapsed;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Assert.False(scrollbar.IsVisible);
            foreach (var column in extraColumns)
                column.Visibility = Visibility.Visible;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Assert.True(scrollbar.IsVisible);
        }
        scroll.ScrollToLeftEnd();

        static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                yield return child;
                foreach (var descendant in Descendants(child))
                    yield return descendant;
            }
        }
    }

    private static async Task AssertFixedProgressArea(MainWindow window)
    {
        var expander = Assert.IsType<Expander>(window.FindName("ProgressDetailsExpander"));
        var area = Assert.IsType<Grid>(window.FindName("ProgressDetailsArea"));
        var path = Assert.IsType<TextBlock>(window.FindName("ProgressCurrentPath"));
        expander.IsExpanded = true;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        path.SetCurrentValue(TextBlock.TextProperty, "file.txt");
        window.UpdateLayout();
        var height = area.ActualHeight;
        Assert.True(height > 0);
        path.SetCurrentValue(TextBlock.TextProperty, new string('a', 1_000) + "\\file.txt");
        window.UpdateLayout();
        Assert.Equal(height, area.ActualHeight);
        path.GetBindingExpression(TextBlock.TextProperty)?.UpdateTarget();
        expander.IsExpanded = false;
    }

    private static async Task AssertComparisonLayout(MainWindow window)
    {
        var layout = Assert.IsType<Grid>(window.Content);
        var resultsPane = Assert.IsType<TabControl>(window.FindName("ResultsPane"));
        var table = Assert.IsType<DataGrid>(window.FindName("ResultGrid"));
        var sidebar = Assert.IsType<ScrollViewer>(window.FindName("ControlsScroll"));
        var actions = Assert.IsType<Border>(window.FindName("SidebarActions"));
        var search = Assert.IsType<TextBox>(window.FindName("SearchBox"));

        Assert.Equal(new[] { "Pick", "Name", "Status", "Action" }, table.Columns.Take(4).Select(column => column.Header));
        foreach (var (size, minimumTableShare) in new[]
        {
            (new Size(1300, 840), 0.70),
            (new Size(window.MinWidth, window.MinHeight), 0.60),
        })
        {
            window.Width = size.Width;
            window.Height = size.Height;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);

            var tableBounds = Bounds(table);
            var sidebarBounds = Bounds(sidebar);
            var actionsBounds = Bounds(actions);
            Assert.True(tableBounds.Right < sidebarBounds.Left);
            Assert.True(tableBounds.Width > sidebarBounds.Width);
            Assert.InRange(table.Columns.Take(4).Sum(column => column.ActualWidth), 400, tableBounds.Width);
            Assert.InRange(tableBounds.Height, resultsPane.ActualHeight * minimumTableShare, resultsPane.ActualHeight);
            Assert.True(Bounds(search).Left > tableBounds.Right);
            Assert.True(sidebarBounds.Bottom <= actionsBounds.Top + 1);
            Assert.True(actionsBounds.Bottom <= layout.ActualHeight + 1);
        }

        Assert.True(sidebar.ScrollableHeight > 0);
        var pinnedActions = Bounds(actions);
        search.BringIntoView();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        Assert.True(sidebar.VerticalOffset > 0);
        Assert.True(Bounds(search).Bottom <= Bounds(sidebar).Bottom + 1);
        Assert.Equal(pinnedActions, Bounds(actions));

        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), layout), element.RenderSize);
    }
}
