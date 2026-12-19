using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task Ambient_controls_are_accessible_and_preserve_a_paused_design() => Scenario(async test =>
    {
        var art = await StartArtwork(test);
        Assert.Equal(AmbientDesign.Weave, art.Design);
        Assert.True(test.Window.ComparisonEmpty.IsVisible);
        AssertArtworkFits(test.Window);
        var pause = ById<Button>(art, "AmbientPause");
        var stop = ById<Button>(art, "AmbientStop");
        var next = ById<Button>(art, "AmbientNext");
        CheckButton(pause, "Pause");
        CheckButton(stop, "Stop");
        CheckButton(next, "Next");
        Click(pause);
        CheckButton(pause, "Resume");
        Assert.Equal(AmbientPlayback.Paused, art.Mode);
        await AssertArtworkQuiet(art);
        var frozen = art.ElapsedSeconds;
        Click(pause);
        Assert.Equal(frozen, art.ElapsedSeconds);
        await WaitFor(() => art.ElapsedSeconds > frozen);
        Click(pause);
        var designs = new HashSet<AmbientDesign> { art.Design };
        for (var i = 0; i < 2; i++)
        {
            Click(next);
            Assert.True(designs.Add(art.Design));
            Assert.Equal(AmbientPlayback.Paused, art.Mode);
            Assert.False(art.IsRunning);
        }
        Click(next);
        Assert.Equal(AmbientDesign.Weave, art.Design);
        Click(pause);
        await WaitFor(() => art.IsRunning && art.ElapsedSeconds > 0);
        Click(stop);
        CheckButton(stop, "Play");
        Assert.Equal(AmbientPlayback.Stopped, art.Mode);
        Assert.False(art.Surface.IsVisible || pause.IsVisible || next.IsVisible);
        await AssertArtworkQuiet(art);
        Click(stop);
        await WaitFor(() => art.IsRunning && pause.IsVisible && next.IsVisible);
        Assert.False(test.Model.Busy);

        static void CheckButton(Button button, string action)
        {
            Assert.True(button.IsVisible && button.IsEnabled && button.Focusable && button.IsTabStop);
            Assert.Contains(action, AutomationProperties.GetName(button), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(action, button.ToolTip?.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(button.IsDefault || button.IsCancel);
        }
    });

    [Fact]
    public Task Ambient_follows_accessibility_changes_without_losing_playback_choices() => Scenario(async test =>
    {
        var art = await StartArtwork(test);
        art.SetPreferences(false, false);
        await AssertArtworkQuiet(art);
        Assert.Equal(AmbientPlayback.Stopped, art.Mode);
        Assert.False(art.Surface.IsVisible);
        Assert.True(art.StopButton.IsVisible);
        Assert.Equal("Play animation", AutomationProperties.GetName(art.StopButton));
        Click(art.StopButton);
        await WaitFor(() => art.IsRunning && art.ElapsedSeconds > 0);

        art.SetPreferences(false, true);
        await AssertArtworkQuiet(art);
        Assert.False(art.Controls.IsVisible || art.Surface.IsVisible);
        Assert.Equal(VerticalAlignment.Center, test.Window.ComparisonEmpty.VerticalAlignment);
        art.SetPreferences(true, false);
        await WaitFor(() => art.IsRunning);
        art.TogglePause();
        var time = art.ElapsedSeconds;
        art.SetPreferences(true, true);
        art.SetPreferences(true, false);
        await WaitFor(() => art.Surface.IsVisible);
        await AssertArtworkQuiet(art);
        Assert.Equal(time, art.ElapsedSeconds);
        art.ToggleStop();
        art.SetPreferences(false, false);
        art.SetPreferences(true, false);
        await AssertArtworkQuiet(art);
        Assert.Equal(AmbientPlayback.Stopped, art.Mode);
    });

    [Fact]
    public Task Ambient_tracks_the_actual_rows_filters_and_free_space() => Scenario(async test =>
    {
        var art = await StartArtwork(test);
        var model = test.Model;
        var window = test.Window;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.HasComparison && model.Banner != null && art.IsRunning);
        Assert.Empty(window.ResultGrid.Items);
        Assert.True(window.ComparisonEmpty.IsVisible);
        AssertArtworkFits(window);

        for (var i = 0; i < 60; i++)
            File.WriteAllText(Path.Combine(test.Source, (i < 8 ? "match-" : "extra-") + i), "");
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Count == 60 && model.Commands["Apply"].CanExecute(null));
        await AssertArtworkQuiet(art);
        Assert.Equal(60, window.ResultGrid.Items.Count);
        model.Search = "match-";
        await WaitFor(() => model.Rows.Count == 8 && art.IsRunning);
        AssertArtworkFits(window);
        var selected = window.ResultGrid.SelectedItem = model.Rows[0];
        var totals = model.Selection;
        Click(ById<Button>(art, "AmbientNext"));
        Assert.Same(selected, window.ResultGrid.SelectedItem);
        Assert.Equal(totals, model.Selection);
        window.Width = 740;
        window.Height = 460;
        await AssertArtworkQuiet(art);
        Assert.Same(selected, window.ResultGrid.SelectedItem);
        window.Width = 1280;
        window.Height = 800;
        await WaitFor(() => art.IsRunning);
        AssertArtworkFits(window);
        model.Search = "nothing matches this";
        await WaitFor(() => model.Rows.Count == 0 && window.ComparisonEmpty.IsVisible && art.IsRunning);
        AssertArtworkFits(window);
        model.RunCommand("ClearFilters");
        await WaitFor(() => model.Rows.Count == 60);
        await AssertArtworkQuiet(art);
    });

    [Fact]
    public Task Ambient_suspends_on_hide_minimize_and_repeated_tab_unloads() => Scenario(async test =>
    {
        var window = test.Window;
        var art = await StartArtwork(test);
        window.WindowState = WindowState.Minimized;
        await AssertArtworkQuiet(art);
        window.WindowState = WindowState.Normal;
        await WaitFor(() => art.IsRunning);
        window.Hide();
        try
        {
            await AssertArtworkQuiet(art);
        }
        finally
        {
            window.Show();
        }
        await WaitFor(() => art.IsRunning);
        art.NextDesign();
        var design = art.Design;
        for (var i = 0; i < 3; i++)
        {
            test.Model.ResultTab = 1;
            await WaitFor(() => !art.IsLoaded);
            await AssertArtworkQuiet(art);
            test.Model.ResultTab = 0;
            await WaitFor(() => art.IsLoaded);
            art.SetPreferences(true, false);
            Assert.Equal(design, art.Design);
            if (i == 0)
            {
                var resumedAt = art.ElapsedSeconds;
                await WaitFor(() => art.IsRunning && art.ElapsedSeconds > resumedAt);
                art.TogglePause();
            }
            else
            {
                Assert.Equal(i == 1 ? AmbientPlayback.Paused : AmbientPlayback.Stopped, art.Mode);
                await AssertArtworkQuiet(art);
                if (i == 1)
                    art.ToggleStop();
            }
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public Task Ambient_respects_preview_rows_before_the_session_is_published(int extra) => Scenario(async test =>
    {
        var art = await StartArtwork(test);
        var model = test.Model;
        foreach (var root in new[] { test.Source, test.Target })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "folder"));
            File.WriteAllText(Path.Combine(folder.FullName, "same"), "same");
        }
        for (var i = 0; i < extra; i++)
            File.WriteAllText(Path.Combine(test.Source, $"file-{i}"), "");
        var disk = new WindowsFileSystem();
        using var release = new ManualResetEventSlim();
        // Hold a nested read after the real root preview reaches the dispatcher.
        ServiceField(model) = new ComparisonService(new TestFormatDisk(disk, disk.Identify(test.Target))
        {
            OnRead = operation => release.Wait(TimeSpan.FromSeconds(10), operation.Token)
        });
        model.Mode = ComparisonMode.Strict;
        model.RunCommand("Compare");
        try
        {
            await WaitFor(() => model.HasProgress && model.Rows.Count == extra + 1);
            Assert.False(model.HasComparison);
            Assert.False(test.Window.ComparisonEmpty.IsVisible);
            if (extra == 0)
            {
                await WaitFor(() => art.IsRunning);
                AssertArtworkFits(test.Window);
            }
            else
                await AssertArtworkQuiet(art);
        }
        finally
        {
            release.Set();
            await WaitFor(() => model.Idle);
        }
        await WaitFor(() => model.HasComparison && model.Banner != null);
        Assert.Equal(extra + 1, model.Rows.Count);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Ambient_playback_is_independent_of_backup_pause_and_cancel(bool fresh) => Scenario(async test =>
    {
        var art = await StartArtwork(test);
        var model = test.Model;
        var path = Path.Combine(test.Source, "sample.txt");
        File.WriteAllText(path, "sample");
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Commands["Apply"].CanExecute(null) && art.IsRunning);
        art.NextDesign();
        var design = art.Design;
        art.TogglePause();
        using var release = new ManualResetEventSlim();
        var copying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AmbientEngine(model) = new CopyEngine(new WindowsFileSystem(test.Store.Recovery), test.Store.Recovery)
        {
            Checkpoint = (checkpoint, _) =>
            {
                if (checkpoint == CopyCheckpoint.StagingCreated)
                {
                    copying.SetResult();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            }
        };
        try
        {
            static void Approve(Window dialog) => Click(ById<Button>(dialog, "ApprovePlan"));
            if (fresh)
                await DriveDialogs(Application.Current, model, "FreshBackup", ("FreshBackup", dialog =>
                {
                    ById<TextBox>(dialog, "FreshOriginal").Text = path;
                    ById<TextBox>(dialog, "FreshParent").Text = test.Target;
                    Click(ById<Button>(dialog, "PrepareFresh"));
                }), ("PlanReview", Approve));
            else
                await DriveDialogs(Application.Current, model, "Apply", ("PlanReview", Approve));
            await copying.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(fresh ? 0 : 1, test.Window.ResultGrid.Items.Count);
            Assert.False(test.Window.ResultGrid.IsEnabled);
            await WaitFor(() => art.IsVisible && art.Surface.IsVisible && art.Controls.IsVisible);
            AssertArtworkFits(test.Window);
            Assert.Equal(AmbientPlayback.Paused, art.Mode);
            Click(ById<Button>(art, "AmbientPause"));
            await WaitFor(() => art.IsRunning);
            Assert.True(model.Busy && model.Commands["Cancel"].CanExecute(null));
            Assert.Equal("Pause", model.PauseLabel);
            await WaitFor(() => art.ElapsedSeconds > 0.15);
            var grid = test.Window.ResultGrid;
            var border = Assert.IsType<Border>(grid.Template.FindName("border", grid));
            Assert.Equal(Assert.IsType<SolidColorBrush>(test.Window.FindResource("CardBackground")).Color,
                Assert.IsType<SolidColorBrush>(border.Background).Color);
            Assert.False(grid.IsEnabled);
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COPYKEEL_TEST_RENDER")))
                DesktopLayoutTests.Capture(test.Window.Workspace, 96, fresh ? "Live-fresh" : "Live-copy");
            model.RunCommand("Pause");
            release.Set();
            await WaitFor(() => model.ProgressHeading == "Paused");
            Click(ById<Button>(art, "AmbientStop"));
            await AssertArtworkQuiet(art);
            Assert.True(model.Busy && model.Commands["Cancel"].CanExecute(null));
            Assert.Equal("Resume", model.PauseLabel);
            model.RunCommand(fresh ? "Cancel" : "Pause");
            await WaitFor(() => model.Idle && model.ResultTab == 1);
        }
        finally
        {
            release.Set();
            if (model.Busy)
                model.RunCommand("Cancel");
            await WaitFor(() => model.Idle);
        }
        Assert.Equal(!fresh, File.Exists(Path.Combine(test.Target, "sample.txt")));
        model.ResultTab = 0;
        await WaitFor(() => art.IsLoaded);
        Assert.Equal(design, art.Design);
        Assert.Equal(AmbientPlayback.Stopped, art.Mode);
        await AssertArtworkQuiet(art);
    });

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "engine")]
    private static extern ref CopyEngine AmbientEngine(MainViewModel model);

    private static async Task<AmbientOverlay> StartArtwork(DesktopCase test)
    {
        test.Window.Width = 1280;
        test.Window.Height = 800;
        test.Model.OriginalPath = test.Source;
        test.Model.BackupPath = test.Target;
        var art = test.Window.Ambient;
        art.SetPreferences(true, false);
        await WaitFor(() => art.IsRunning && art.FrameCount > 1);
        return art;
    }

    private static async Task AssertArtworkQuiet(AmbientOverlay art)
    {
        await WaitFor(() => !art.IsRunning);
        await art.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var before = (art.FrameCount, art.ElapsedSeconds);
        // Outlast even the slowest adaptive cadence.
        await Task.Delay(210);
        Assert.Equal(before, (art.FrameCount, art.ElapsedSeconds));
    }

    private static void AssertArtworkFits(MainWindow window)
    {
        window.UpdateLayout();
        var table = window.ResultGrid;
        var bounds = window.Ambient.ArtBounds;
        Assert.True(bounds.Width > 0 && bounds.Height > 0);
        Assert.True(new Rect(table.RenderSize).Contains(bounds));
        Assert.True(bounds.Top >= table.ColumnHeaderHeight);
        var controller = window.Ambient.Controls;
        var area = controller.TransformToVisual(table).TransformBounds(new Rect(controller.RenderSize));
        Assert.True(bounds.Contains(area));
        Assert.True(area.Right > bounds.Left + 0.9 * bounds.Width);
        Assert.True(area.Bottom > bounds.Top + 0.9 * bounds.Height);
        var preceding = table.HasItems
            ? Assert.IsType<DataGridRow>(table.ItemContainerGenerator.ContainerFromIndex(table.Items.Count - 1))
            : (FrameworkElement)window.ComparisonEmpty;
        if (preceding.IsVisible)
            Assert.True(preceding.TranslatePoint(new Point(0, preceding.ActualHeight), table).Y <= bounds.Top + 1);
        if (table.IsEnabled)
        {
            var point = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var hit = Assert.IsAssignableFrom<DependencyObject>(window.InputHitTest(table.TranslatePoint(point, window)));
            Assert.True(ReferenceEquals(table, hit) || table.IsAncestorOf(hit));
        }
    }
}
