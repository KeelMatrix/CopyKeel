using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

internal static class DesktopLayoutTests
{
    public static async Task Run(CopyKeel.App.App app, MainWindow window, MainViewModel model)
    {
        var initial = (window.Width, window.Height);
        var root = Path.Combine(Path.GetTempPath(), $"CopyKeel-layout-{Guid.NewGuid():N}");
        var source = Directory.CreateDirectory(Path.Combine(root, "Original")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        var state = new LocalState(Path.Combine(root, "State"));
        state.SaveSettings(new AppSettings { PageSize = 100 });
        var tested = new MainWindow(state) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        try
        {
            Assert.False(model.HasComparison);
            await ShowLayout(app, window, 740, 460, AppTheme.Light, 96, "setup");
            Assert.True(window.ComparisonEmpty.IsVisible);
            Assert.False(window.ApplyButton.IsVisible);
            Assert.True(window.CompareButton.IsVisible);
            Assert.Same(app.Resources["KeelAccent"], window.CompareButton.Background);
            await AssertColumnsScroll(window);

            Directory.CreateDirectory(Path.Combine(source, "Albums"));
            File.WriteAllText(Path.Combine(source, "Albums", "sunset.txt"), "sunset");
            for (var index = 0; index < 104; index++)
                File.WriteAllText(Path.Combine(source, $"Invoice {index:D3}.txt"), "invoice");
            var vm = (MainViewModel)tested.DataContext;
            tested.Show();
            await Until(() => vm.Idle);
            vm.OriginalPath = source;
            vm.BackupPath = backup;
            vm.Depth = vm.Depths.Single(choice => choice.Depth == 1);
            vm.RunCommand("Compare");
            await Until(() => vm.Idle && vm.Rows.Count == 100);
            await ShowLayout(app, tested, 1280, 800, AppTheme.Dark, 96, "comparison");
            await ShowLayout(app, tested, 960, 620, AppTheme.Light, 144, "laptop");
            await ShowLayout(app, tested, 740, 460, AppTheme.Dark, 192, "compact");
            await AssertColumnsScroll(tested);
            await CheckSelection(tested, vm);
            await CheckProgressArea(tested);
        }
        finally
        {
            tested.Close();
            window.Width = initial.Width;
            window.Height = initial.Height;
            app.ApplyTheme(model.Settings.Theme);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckSelection(MainWindow window, MainViewModel vm)
    {
        var table = window.ResultGrid;
        Assert.True(window.ApplyButton.IsVisible);
        Assert.Same(window.FindResource("KeelAccent"), window.ApplyButton.Background);
        Assert.NotSame(window.ApplyButton.Background, window.CompareButton.Background);
        Assert.False(vm.Commands["Rescan"].CanExecute(null));
        Assert.False(vm.Commands["Prepare"].CanExecute(null));
        var scroll = Descendants(table).OfType<ScrollViewer>().First();
        scroll.ScrollToVerticalOffset(12);
        await Idle();
        Assert.True(scroll.VerticalOffset > 0);
        var originalOffset = scroll.VerticalOffset;
        var previous = vm.Rows;
        vm.Flat = true;
        await Until(() => previous != vm.Rows);
        await Idle();
        Assert.Equal(originalOffset, scroll.VerticalOffset);
        previous = vm.Rows;
        vm.Flat = false;
        await Until(() => previous != vm.Rows);
        await Idle();
        Assert.Equal(originalOffset, scroll.VerticalOffset);
        scroll.ScrollToHome();
        var row = vm.Rows.First(item => item.Entry.Original?.IsDirectory == false);
        table.SelectedItem = row;
        Assert.True(vm.Commands["Rescan"].CanExecute(null));
        Assert.False(vm.Commands["Prepare"].CanExecute(null));
        Press(table, Key.Space);
        await Until(() => vm.Idle && row.Picked == false);
        Assert.Same(row, table.SelectedItem);
        Assert.Same(row, vm.Rows.Single(item => item.Handle == row.Handle));
        vm.RunCommand("Next");
        await Until(() => vm.Rows.Count == 5);
        Assert.False(vm.Commands["Next"].CanExecute(null));
        vm.RunCommand("Previous");
        await Until(() => vm.Rows.Count == 100);
        vm.Search = "Albums";
        await Until(() => vm.Rows.Count == 1);
        var folder = vm.Rows[0];
        Assert.True(folder.Unscanned);
        Assert.False(folder.CanExpand);
        Assert.True(vm.HasFilters && vm.EffectiveFlat);
        Assert.Contains("hidden", vm.Selection);
        table.SelectedItem = folder;
        Assert.True(vm.ShowPrepare);
        vm.RunCommand("ClearFilters");
        await Until(() => vm.Rows.Count == 100 && !vm.HasFilters);
        await Idle();
        Assert.Equal(folder.Handle, Assert.IsType<ResultRow>(table.SelectedItem).Handle);
        vm.Search = "no matches";
        await Until(() => vm.Rows.Count == 0);
        await Idle();
        Assert.True(window.ComparisonEmpty.IsVisible);
        Assert.False(vm.Commands["Prepare"].CanExecute(null));
        vm.RunCommand("ClearFilters");
        await Until(() => vm.Rows.Count == 100);
        await Idle();
        Assert.Equal(folder.Handle, Assert.IsType<ResultRow>(table.SelectedItem).Handle);
        Assert.True(vm.Commands["Prepare"].CanExecute(null));
        Press(table, Key.Enter);
        await Until(() => vm.Idle && vm.Rows.Any(row => row.Name == "sunset.txt"));
        Assert.True(vm.Rows.Single(row => row.Name == "Albums").Expanded);
        vm.Search = "sunset";
        await Until(() => vm.Rows.Count == 1);
        vm.RunCommand("ClearFilters");
        await Until(() => vm.Rows.Count == 100);
        Assert.True(vm.Rows.Single(row => row.Name == "Albums").Expanded);

        static void Press(DataGrid table, Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(table), 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            table.RaiseEvent(args);
            Assert.True(args.Handled);
        }
    }

    private static async Task AssertColumnsScroll(MainWindow window)
    {
        var table = window.ResultGrid;
        await Idle();
        var scroll = Descendants(table).OfType<ScrollViewer>().First();
        Assert.True(scroll.ScrollableWidth > 0);
        var bar = Descendants(scroll).OfType<ScrollBar>().First(item => item.Orientation == Orientation.Horizontal);
        Assert.True(bar.IsVisible && bar.IsEnabled && bar.ActualHeight > 0);
        scroll.ScrollToRightEnd();
        await Idle();
        Assert.InRange(scroll.HorizontalOffset, scroll.ScrollableWidth - 1, scroll.ScrollableWidth);
        var lastColumn = table.Columns.Last(column => column.Visibility == Visibility.Visible);
        var header = Assert.Single(Descendants(table).OfType<DataGridColumnHeader>(), item => item.Column == lastColumn);
        var right = header.TranslatePoint(new Point(header.ActualWidth, 0), table).X;
        Assert.InRange(right, header.ActualWidth, table.ActualWidth + 1);
        scroll.ScrollToLeftEnd();
        await Idle();
    }

    private static async Task CheckProgressArea(MainWindow window)
    {
        var expander = window.ProgressDetailsExpander;
        window.ProgressPanel.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
        window.SidebarActions.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        window.ControlsScroll.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        expander.IsExpanded = true;
        await Idle();
        var path = window.ProgressCurrentPath;
        path.SetCurrentValue(TextBlock.TextProperty, "file.txt");
        window.UpdateLayout();
        var height = window.ProgressDetailsArea.ActualHeight;
        Assert.True(height > 0);
        path.SetCurrentValue(TextBlock.TextProperty, new string('a', 1_000) + "\\file.txt");
        window.UpdateLayout();
        Assert.Equal(height, window.ProgressDetailsArea.ActualHeight);
        AssertInWindow(window.BrandMark, window);
        AssertInWindow(window.CancelOperation, window);
    }

    private static async Task ShowLayout(CopyKeel.App.App app, MainWindow window, double width, double height,
        AppTheme theme, int dpi, string name)
    {
        app.ApplyTheme(theme);
        window.Width = width;
        window.Height = height;
        await Idle();
        window.UpdateLayout();
        AssertInWindow(window.BrandMark, window);
        Assert.IsAssignableFrom<BitmapSource>(window.BrandMark.Source);
        Assert.NotNull(window.Icon);
        AssertInWindow(window.CompareButton, window);
        AssertInWindow(window.SidebarActions, window);
        AssertInWindow(window.ResultGrid, window);
        if (window.ApplyButton.IsVisible)
        {
            AssertInWindow(window.ApplyButton, window);
            AssertInWindow(window.SearchBox, window);
        }
        Assert.True(window.ResultGrid.ActualWidth > window.SidebarActions.ActualWidth);
        Assert.True(window.ResultGrid.ActualHeight > 95);
        Capture(window.Workspace, dpi, name);
    }

    public static void Capture(FrameworkElement view, int dpi, string name)
    {
        var surface = new DrawingVisual();
        VisualTreeHelper.SetRootDpi(surface, new DpiScale(dpi / 96d, dpi / 96d));
        var bounds = new Rect(view.RenderSize);
        var brush = new VisualBrush(view)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect((Point)VisualTreeHelper.GetOffset(view), view.RenderSize)
        };
        using (var draw = surface.RenderOpen())
            draw.DrawRectangle(brush, null, bounds);
        var image = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth * dpi / 96),
            (int)Math.Ceiling(view.ActualHeight * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
        image.Render(surface);
        if (Environment.GetEnvironmentVariable("COPYKEEL_TEST_RENDER") is { Length: > 0 } destination)
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(destination, $"{name}-{dpi}.png"));
            png.Save(file);
        }
    }

    private static void AssertInWindow(FrameworkElement element, MainWindow window)
    {
        Assert.True(element.IsVisible, element.Name);
        var point = element.TranslatePoint(new Point(), window.Workspace);
        Assert.InRange(point.X, -1, window.Workspace.ActualWidth - element.ActualWidth + 1);
        Assert.InRange(point.Y, -1, window.Workspace.ActualHeight - element.ActualHeight + 1);
    }

    internal static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static async Task Idle() =>
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!predicate())
            await Task.Delay(20, timeout.Token);
    }
}
