using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace CopyKeel.App;

internal enum AmbientPlayback { Playing, Paused, Stopped }

internal sealed partial class AmbientOverlay : Canvas
{
    private static readonly DependencyProperty ThemeSurfaceProperty = DependencyProperty.Register(
        "ThemeSurface", typeof(Brush), typeof(AmbientOverlay),
        new PropertyMetadata(null, (sender, _) => ((AmbientOverlay)sender).Redraw()));

    private readonly DispatcherTimer timer = new(DispatcherPriority.Background);
    private readonly AmbientCadence cadence = new(RenderCapability.Tier >> 16);
    private AmbientPattern pattern = new(AmbientDesign.Weave, Random.Shared.Next(), 0);
    private AmbientPlayback preference = AmbientPlayback.Playing;
    private bool motionAllowed;
    private bool explicitPlay;
    private bool highContrast;
    private bool failed;
    private long lastTick;
    private Window? owner;
    private DataGrid table = null!;
    private FrameworkElement guide = null!;
    private DispatcherOperation? layout;

    internal AmbientPlayback Mode => preference == AmbientPlayback.Playing && !motionAllowed && !explicitPlay
        ? AmbientPlayback.Stopped : preference;
    internal AmbientDesign Design => pattern.Design;
    internal Rect ArtBounds { get; private set; } = Rect.Empty;
    internal bool IsRunning => timer.IsEnabled;
    internal double ElapsedSeconds { get; private set; }
    internal long FrameCount { get; private set; }
    internal double LastFrameMilliseconds { get; private set; }

    public AmbientOverlay()
    {
        InitializeComponent();
        timer.Interval = cadence.Interval;
        timer.Tick += Tick;
        SetResourceReference(ThemeSurfaceProperty, "CardBackground");
        Loaded += OnLoaded;
        Unloaded += Detach;
        IsVisibleChanged += VisibilityChanged;
        SizeChanged += SizeUpdated;
    }

    internal void Attach(DataGrid grid, FrameworkElement guidance)
    {
        table = grid;
        guide = guidance;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (failed || table is null || owner is not null || Window.GetWindow(this) is not { } window)
            return;
        owner = window;
        owner.StateChanged += WindowChanged;
        owner.Closed += Detach;
        SystemParameters.StaticPropertyChanged += PreferencesChanged;
        table.IsEnabledChanged += VisibilityChanged;
        table.ItemContainerGenerator.ItemsChanged += ItemsChanged;
        table.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Scrolled));
        guide.IsVisibleChanged += VisibilityChanged;
        guide.SizeChanged += SizeUpdated;
        SetPreferences(SystemParameters.ClientAreaAnimation, SystemParameters.HighContrast);
    }

    private void Detach(object? sender, EventArgs e)
    {
        if (owner is null)
            return;
        owner.StateChanged -= WindowChanged;
        owner.Closed -= Detach;
        owner = null;
        SystemParameters.StaticPropertyChanged -= PreferencesChanged;
        table.IsEnabledChanged -= VisibilityChanged;
        table.ItemContainerGenerator.ItemsChanged -= ItemsChanged;
        table.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Scrolled));
        guide.IsVisibleChanged -= VisibilityChanged;
        guide.SizeChanged -= SizeUpdated;
        HideArtwork();
    }

    private void PreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast) or null or "")
            SetPreferences(SystemParameters.ClientAreaAnimation, SystemParameters.HighContrast);
    }

    internal void SetPreferences(bool clientAreaAnimation, bool highContrast)
    {
        if (motionAllowed != clientAreaAnimation)
            explicitPlay = false;
        motionAllowed = clientAreaAnimation;
        this.highContrast = highContrast;
        UpdateControls();
        RequestLayout();
    }

    private void Pause_Click(object sender, RoutedEventArgs args) => TogglePause();
    private void Stop_Click(object sender, RoutedEventArgs args) => ToggleStop();
    private void Next_Click(object sender, RoutedEventArgs args) => NextDesign();

    internal void TogglePause()
    {
        if (Mode == AmbientPlayback.Stopped)
            return;
        preference = Mode == AmbientPlayback.Playing ? AmbientPlayback.Paused : AmbientPlayback.Playing;
        explicitPlay = preference == AmbientPlayback.Playing;
        UpdateControls();
        UpdateTimer();
    }

    internal void ToggleStop()
    {
        preference = Mode == AmbientPlayback.Stopped ? AmbientPlayback.Playing : AmbientPlayback.Stopped;
        explicitPlay = preference == AmbientPlayback.Playing;
        ElapsedSeconds = 0;
        UpdateControls();
        UpdateLayoutArea();
    }

    internal void NextDesign()
    {
        if (Mode == AmbientPlayback.Stopped)
            return;
        var next = Design switch
        {
            AmbientDesign.Weave => AmbientDesign.Tide,
            AmbientDesign.Tide => AmbientDesign.Bloom,
            _ => AmbientDesign.Weave
        };
        pattern = new(next, Random.Shared.Next());
        ElapsedSeconds = 0;
        lastTick = Stopwatch.GetTimestamp();
        Redraw();
    }

    private void UpdateControls()
    {
        var stopped = Mode == AmbientPlayback.Stopped;
        PauseButton.Visibility = NextButton.Visibility = stopped ? Visibility.Collapsed : Visibility.Visible;
        PauseButton.ToolTip = Mode == AmbientPlayback.Paused ? "Resume animation" : "Pause animation";
        StopButton.ToolTip = stopped ? "Play animation" : "Stop animation";
        PauseIcon.Data = (Geometry)Resources[Mode == AmbientPlayback.Paused ? "PlayShape" : "PauseShape"];
        StopIcon.Data = (Geometry)Resources[stopped ? "PlayShape" : "StopShape"];
    }

    private void WindowChanged(object? sender, EventArgs e) => RequestLayout();
    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => RequestLayout();
    private void SizeUpdated(object sender, SizeChangedEventArgs e) => RequestLayout();
    private void ItemsChanged(object sender, ItemsChangedEventArgs e) => RequestLayout();

    private void Scrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0 || e.ExtentHeightChange != 0)
            RequestLayout();
    }

    private bool CanDisplay => !failed && !highContrast && IsVisible &&
        owner is { IsVisible: true, WindowState: not WindowState.Minimized } && table.IsVisible;

    private void RequestLayout()
    {
        if (owner is null)
            return;
        // Hide the old bounds immediately. A preview or a replacement page
        // can arrive before WPF has arranged the new row containers.
        timer.Stop();
        Surface.Visibility = Controls.Visibility = Visibility.Collapsed;
        ArtBounds = Rect.Empty;
        if (!CanDisplay)
        {
            HideArtwork();
            return;
        }
        layout ??= Dispatcher.InvokeAsync(() =>
        {
            layout = null;
            UpdateLayoutArea();
        }, DispatcherPriority.Loaded);
    }

    private void UpdateLayoutArea()
    {
        try
        {
            // Fluent's Disabled storyboard paints white over the dark grid.
            // Restore the theme after that transition, leaving input disabled.
            if (CanDisplay && !table.IsEnabled)
                VisualStateManager.GoToState(table, "Normal", false);
            var bounds = CanDisplay ? FindSpace() : Rect.Empty;
            if (bounds.Width < 240 || bounds.Height < 160)
            {
                HideArtwork();
                return;
            }

            ArtBounds = bounds;
            var stopped = Mode == AmbientPlayback.Stopped;
            PositionGuide(!stopped);
            SetRight(Controls, ActualWidth - bounds.Right + 9);
            SetBottom(Controls, ActualHeight - bounds.Bottom + 8);
            Controls.Visibility = Visibility.Visible;
            if (stopped)
            {
                Surface.Visibility = Visibility.Collapsed;
                Surface.Clear();
            }
            else
            {
                SetLeft(Surface, bounds.Left);
                SetTop(Surface, bounds.Top);
                Surface.Width = bounds.Width;
                Surface.Height = bounds.Height - 30;
                Surface.Visibility = Visibility.Visible;
                Redraw();
            }
            UpdateTimer();
        }
        catch (Exception)
        {
            DisableArtwork();
        }
    }

    private Rect FindSpace()
    {
        if (table.Template?.FindName("DG_ScrollViewer", table) is not ScrollViewer scroll ||
            scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is not ScrollContentPresenter viewport ||
            !viewport.IsVisible || !viewport.IsArrangeValid || scroll.ScrollableHeight > 0)
            return Rect.Empty;

        var bounds = new Rect(viewport.TranslatePoint(default, this), viewport.RenderSize);
        bounds.Intersect(new Rect(RenderSize));
        if (bounds.IsEmpty)
            return Rect.Empty;
        var top = bounds.Top;
        if (table.Items.Count != 0)
        {
            // Never realize a row to make room for decoration.
            if (table.ItemContainerGenerator.ContainerFromIndex(table.Items.Count - 1) is not DataGridRow
                { IsVisible: true, IsArrangeValid: true, ActualHeight: > 0 } last)
                return Rect.Empty;
            top = Math.Max(top, last.TranslatePoint(new Point(0, last.ActualHeight), this).Y + 3);
        }
        else if (guide.IsVisible)
            top = Math.Max(top, GuideTop + guide.ActualHeight + 8);
        return top < bounds.Bottom ? new Rect(bounds.Left, top, bounds.Width, bounds.Bottom - top) : Rect.Empty;
    }

    private double GuideTop => table.ColumnHeaderHeight + 18;

    private void PositionGuide(bool aboveArt)
    {
        guide.VerticalAlignment = aboveArt ? VerticalAlignment.Top : VerticalAlignment.Center;
        guide.Margin = new Thickness(16, aboveArt ? GuideTop : 33, 16, 10);
    }

    private void HideArtwork()
    {
        layout?.Abort();
        layout = null;
        timer.Stop();
        ArtBounds = Rect.Empty;
        Surface.Visibility = Controls.Visibility = Visibility.Collapsed;
        PositionGuide(false);
    }

    private void UpdateTimer()
    {
        if (Mode != AmbientPlayback.Playing || ArtBounds.IsEmpty || !CanDisplay)
            timer.Stop();
        else if (!timer.IsEnabled)
        {
            // The results grid is locked while the operation UI owns the
            // workspace. Change only the tick budget, never the animation clock.
            cadence.DuringOperation = !table.IsEnabled;
            timer.Interval = cadence.Interval;
            lastTick = Stopwatch.GetTimestamp();
            timer.Start();
        }
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (!timer.IsEnabled)
            return;
        var now = Stopwatch.GetTimestamp();
        var interval = Stopwatch.GetElapsedTime(lastTick, now);
        lastTick = now;
        ElapsedSeconds += interval.TotalSeconds;
        Redraw();
        cadence.Observe(interval, LastFrameMilliseconds);
        if (timer.Interval != cadence.Interval)
            timer.Interval = cadence.Interval;
    }

    private void Redraw()
    {
        if (ArtBounds.IsEmpty || Mode == AmbientPlayback.Stopped || !CanDisplay)
            return;
        try
        {
            var start = Stopwatch.GetTimestamp();
            var dark = GetValue(ThemeSurfaceProperty) is SolidColorBrush { Color.G: < 128 };
            if (!Surface.Draw(pattern, ElapsedSeconds, dark))
                return;
            LastFrameMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            FrameCount++;
        }
        catch (Exception)
        {
            DisableArtwork();
        }
    }

    private void DisableArtwork()
    {
        // A decorative failure must never interrupt a backup or its reporting.
        failed = true;
        HideArtwork();
    }
}

// DispatcherTimer posts only one pending tick. A missed deadline advances
// active time once, without trying to render any intermediate frames.
internal sealed class AmbientCadence
{
    private static readonly int[] intervals = [42, 63, 96, 150];
    private readonly int fastest;
    private int level, slow, steady;

    internal AmbientCadence(int renderTier)
    {
        // Software rasterization costs considerably more than submission.
        fastest = level = Math.Clamp(2 - renderTier, 0, 2);
    }

    internal bool DuringOperation { get; set; }
    private bool LimitedByOperation => DuringOperation && level == 0;
    internal TimeSpan Interval => TimeSpan.FromMilliseconds(LimitedByOperation ? 60 : intervals[level]);

    internal void Observe(TimeSpan gap, double submissionMilliseconds)
    {
        if (submissionMilliseconds > 1.2 || gap > Interval * 1.6)
        {
            steady = 0;
            if (++slow >= 4)
            {
                level = LimitedByOperation ? 2 : Math.Min(level + 1, intervals.Length - 1);
                slow = 0;
            }
        }
        else
        {
            slow = Math.Max(slow - 1, 0);
            if (level > fastest && ++steady >= 80)
            {
                level--;
                steady = 0;
            }
        }
    }
}
