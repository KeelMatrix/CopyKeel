using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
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
                    var window = new MainWindow(store);
                    window.ApplyTemplate();
                    Assert.IsType<DataGrid>(window.FindName("ResultGrid"));
                    var model = Assert.IsType<MainViewModel>(window.DataContext);
                    var profiles = Assert.IsType<ComboBox>(window.FindName("ProfileBox"));
                    var placeholder = Assert.IsType<TextBlock>(window.FindName("ProfilePlaceholder"));
                    var depth = Assert.IsType<ComboBox>(window.FindName("DepthBox"));
                    var modes = Assert.IsType<ComboBox>(window.FindName("ModeBox"));
                    var explanation = Assert.IsType<TextBlock>(window.FindName("ModeExplanation"));
                    var banner = Assert.IsType<Border>(window.FindName("ComparisonStatusBanner"));
                    var bannerTitle = Assert.IsType<TextBlock>(window.FindName("ComparisonStatusTitle"));
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);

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

                    _ = new WindowInteropHelper(window).EnsureHandle();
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

                    model.OriginalPath = source;
                    model.BackupPath = target;
                    model.RunCommand("Compare");
                    await WaitFor(() => model.Rows.Count == 1 && model.Status == "Comparison finished.");
                    Assert.Equal(Visibility.Visible, banner.Visibility);
                    Assert.Equal("Backup needed", bannerTitle.Text);
                    Assert.Same(app.Resources["ComparisonYellowSurface"], banner.Background);
                    Assert.Equal("ui-test.txt", Assert.Single(model.Rows).Name);
                    Assert.Contains("1 files", model.Selection, StringComparison.Ordinal);
                    model.RunCommand("DryRun");
                    await WaitFor(() => model.ReportSummary.Contains("1 validated", StringComparison.Ordinal));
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
}
