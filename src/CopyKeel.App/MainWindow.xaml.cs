using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel model;
    private bool restoringGrid;
    private GridContext? priorGrid;
    private sealed record GridContext(Guid Session, HashSet<NodeHandle> Highlighted, NodeHandle? Current, NodeHandle Top,
        DataGridColumn? Column, double Vertical, double Horizontal, bool HadFocus);

    public MainWindow() : this(new LocalState()) { }

    internal MainWindow(LocalState store, Action<string, bool>? launchExplorer = null)
    {
        InitializeComponent();
        Ambient.Attach(ResultGrid, ComparisonEmpty);
        foreach (var button in new[] { ProfileMenuButton, ToolsMenuButton, ChecksMenuButton, ColumnsMenuButton })
            DropDowns.Attach(button);
        model = new(this, store, launchExplorer);
        model.PropertyChanged += ModelChanged;
        DataContext = model;
        SetPrimaryAction();
        var hidden = model.Settings.HiddenColumns;
        if (model.Settings.Window is null && hidden.Length == 0)
            hidden = ["OriginalTime", "BackupTime", "Verification", "Scan"];
        foreach (var column in ResultGrid.Columns)
            if (column.SortMemberPath is not ("" or "Name") && hidden.Contains(column.SortMemberPath))
                column.Visibility = Visibility.Collapsed;
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        if (model.Settings.Window is { } saved)
        {
            Width = Math.Max(MinWidth, Math.Min(saved.Width, SystemParameters.VirtualScreenWidth));
            Height = Math.Max(MinHeight, Math.Min(saved.Height, SystemParameters.VirtualScreenHeight));
            if (saved.Left > SystemParameters.VirtualScreenLeft - Width + 120 &&
                saved.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 120 &&
                saved.Top >= SystemParameters.VirtualScreenTop &&
                saved.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = saved.Left;
                Top = saved.Top;
            }
            if (saved.Maximized)
                WindowState = WindowState.Maximized;
            else if (saved.Left >= area.Left && saved.Left < area.Right && saved.Top >= area.Top && saved.Top < area.Bottom)
            {
                Width = Math.Min(Width, area.Width);
                Height = Math.Min(Height, area.Height);
                Left = Math.Min(saved.Left, area.Right - Width);
                Top = Math.Min(saved.Top, area.Bottom - Height);
            }
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await model.Start();

    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;
        SidebarWidth.Width = new GridLength(Math.Clamp(e.NewSize.Width * 0.27, 263, 320));
        ResultGrid.FrozenColumnCount = e.NewSize.Width < 830 ? 1 : 2;
        StatusFilter.Width = e.NewSize.Width < 800 ? 127 : 152;
        var compact = e.NewSize.Width < 875;
        if (compact != compactColumns)
        {
            compactColumns = compact;
            ResultGrid.Columns[1].Width = compact ? 154 : 218;
            ResultGrid.Columns[2].Width = compact ? 109 : 142;
            ResultGrid.Columns[3].Width = compact ? 88 : 110;
        }
    }

    private bool compactColumns;

    private void SetPrimaryAction()
    {
        if (model.ShowReviewAndCopy)
        {
            CompareButton.ClearValue(BackgroundProperty);
            CompareButton.ClearValue(BorderBrushProperty);
            CompareButton.ClearValue(ForegroundProperty);
            CompareButton.ClearValue(FontWeightProperty);
        }
        else
        {
            CompareButton.SetResourceReference(BackgroundProperty, "KeelAccent");
            CompareButton.SetResourceReference(BorderBrushProperty, "KeelAccent");
            CompareButton.SetResourceReference(ForegroundProperty, "KeelAccentForeground");
            CompareButton.FontWeight = FontWeights.SemiBold;
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (model.Busy)
        {
            e.Cancel = true;
            if (model.Commands["Cancel"].CanExecute(null) &&
                MessageBox.Show(this,
                    "Stop at the next safe point? Completed changes stay in the backup. CopyKeel will stay open so you can check the result.",
                    "Cancel current operation?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                model.RunCommand("Cancel");
            return;
        }
        var bounds = RestoreBounds;
        if (bounds.IsEmpty)
            return;
        try
        {
            model.SaveWindow(new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                WindowState == WindowState.Maximized), ResultGrid.Columns.Where(column => column.Visibility != Visibility.Visible &&
                column.SortMemberPath.Length > 0).Select(column => column.SortMemberPath).ToArray());
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, failure.Message, "CopyKeel settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Path_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Path_Drop(object sender, DragEventArgs e)
    {
        // The same asynchronous path validation handles typing, browsing and drops.
        if (model.Idle && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
        {
            if (ReferenceEquals(sender, OriginalPathBox))
                model.OriginalPath = paths[0];
            else
                model.BackupPath = paths[0];
        }
        e.Handled = true;
    }

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        if (menu.IsOpen)
        {
            menu.IsOpen = false;
            return;
        }
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        UpdateMenuCommands(menu);
        menu.IsOpen = true;
    }

    private void ResultsMenu_Opened(object sender, RoutedEventArgs e) => UpdateMenuCommands((ContextMenu)sender);

    private void UpdateMenuCommands(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
            if (item.Tag is string action)
                item.IsEnabled = model.Commands[action].CanExecute(null);
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string action })
            model.RunCommand(action);
    }

    private void Columns_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        menu.Items.Clear();
        foreach (var column in ResultGrid.Columns.Where(column => column.SortMemberPath is not ("" or "Name")))
        {
            var toggle = new MenuItem { Header = column.Header, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible,
                StaysOpenOnClick = true };
            toggle.Click += (_, _) => column.Visibility = toggle.IsChecked ? Visibility.Visible : Visibility.Collapsed;
            menu.Items.Add(toggle);
        }
    }

    private void Results_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!restoringGrid)
            model?.Highlight(ResultGrid.SelectedItems.OfType<ResultRow>());
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(MainViewModel.ShowReviewAndCopy))
            SetPrimaryAction();
        if (change.PropertyName != nameof(MainViewModel.Rows))
            return;
        // WPF clears its selection while changing ItemsSource. Restore only the
        // same handles from this session, without publishing transient changes.
        restoringGrid = true;
        try
        {
            ReplacePage(model.Rows);
        }
        finally
        {
            restoringGrid = false;
        }
    }

    private void ReplacePage(IReadOnlyList<ResultRow> next)
    {
        var scroll = ResultGrid.Template?.FindName("DG_ScrollViewer", ResultGrid) as ScrollViewer;
        if (ResultGrid.Items.Count > 0 && ResultGrid.Items[0] is ResultRow first)
        {
            var selected = ResultGrid.SelectedItems.OfType<ResultRow>().Select(row => row.Handle).ToHashSet();
            var top = (ResultRow)ResultGrid.Items[Math.Clamp((int)(scroll?.VerticalOffset ?? 0), 0, ResultGrid.Items.Count - 1)];
            if (selected.Count != 0 || priorGrid is null || priorGrid.Session != first.Session)
                priorGrid = new(first.Session, selected, (ResultGrid.CurrentItem as ResultRow)?.Handle,
                    top.Handle, ResultGrid.CurrentColumn, scroll?.VerticalOffset ?? 0, scroll?.HorizontalOffset ?? 0,
                    ResultGrid.IsKeyboardFocusWithin);
        }
        ResultGrid.ItemsSource = next;
        if (!model.HasComparison)
            priorGrid = null;
        if (priorGrid is not { } saved || next.Count == 0 || next[0].Session != saved.Session)
            return;
        ResultRow? current = null;
        int? topIndex = null;
        for (var i = 0; i < next.Count; i++)
        {
            var row = next[i];
            if (row.Handle == saved.Top)
                topIndex = i;
            if (!saved.Highlighted.Contains(row.Handle))
                continue;
            ResultGrid.SelectedItems.Add(row);
            if (row.Handle == saved.Current)
                current = row;
        }
        scroll?.ScrollToHorizontalOffset(saved.Horizontal);
        if (topIndex is { } index)
            scroll?.ScrollToVerticalOffset(index);
        if (ResultGrid.SelectedItems.Count > 0)
        {
            model.Highlight(ResultGrid.SelectedItems.OfType<ResultRow>());
            if (topIndex is null)
                scroll?.ScrollToVerticalOffset(saved.Vertical);
            if (current is not null && saved.Column is { } column)
            {
                ResultGrid.CurrentCell = new(current, column);
                if (saved.HadFocus && (ResultGrid.IsKeyboardFocusWithin || Keyboard.FocusedElement is null))
                    ResultGrid.Focus();
            }
            priorGrid = null;
        }
        else if (!model.HasFilters)
            priorGrid = null;
    }

    private void Results_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject element ||
            ItemsControl.ContainerFromElement(ResultGrid, element) is not DataGridRow row)
            ResultGrid.UnselectAll();
        else if (!row.IsSelected)
        {
            ResultGrid.SelectedItem = row.Item;
            row.Focus();
        }
    }

    private void Results_Sorting(object sender, DataGridSortingEventArgs e)
    {
        if (!Enum.TryParse<ResultField>(e.Column.SortMemberPath, out var field))
            return;
        var descending = e.Column.SortDirection == ListSortDirection.Ascending;
        foreach (var column in ResultGrid.Columns)
            column.SortDirection = null;
        e.Column.SortDirection = descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        model.SortBy(field, descending);
        e.Handled = true;
    }

    private void Results_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultGrid.SelectedItem is ResultRow { CanExpand: true } row && e.OriginalSource is DependencyObject node)
        {
            while (node is not null && node is not DataGridRow)
            {
                if (node is ButtonBase)
                    return;
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            if (node is DataGridRow)
                model.RunCommand("ToggleFolder", row);
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && model.HasComparison && model.Idle)
        {
            model.ResultTab = 0;
            Dispatcher.InvokeAsync(() =>
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
            }, DispatcherPriority.Loaded);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin && model.Idle)
        {
            model.RunCommand("ClearFilters");
            e.Handled = true;
        }
        else if (e.SystemKey is Key.PageUp or Key.PageDown && Keyboard.Modifiers == ModifierKeys.Alt &&
            model.ResultTab == 0 && model.HasComparison)
        {
            model.RunCommand(e.SystemKey == Key.PageUp ? "Previous" : "Next");
            e.Handled = true;
        }
        else if (InTable(e) && e.Key == Key.Space)
        {
            model.RunCommand("ToggleRows");
            e.Handled = true;
        }
        else if (InTable(e) &&
            e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && ResultGrid.SelectedItem is ResultRow row)
        {
            if (row.CanExpand)
                model.RunCommand("ToggleFolder", row);
            else if (row.NeedsReview)
                model.RunCommand("ReviewRow", row);
            e.Handled = true;
        }

        bool InTable(KeyEventArgs key) => ReferenceEquals(key.OriginalSource, ResultGrid) ||
            ResultGrid.IsKeyboardFocusWithin && Keyboard.FocusedElement is not ButtonBase;
    }
}
