using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel model;

    public MainWindow() : this(new LocalState()) { }

    internal MainWindow(LocalState store, Action<string, bool>? launchExplorer = null)
    {
        InitializeComponent();
        model = new(this, store, launchExplorer);
        DataContext = model;
        foreach (var column in ResultGrid.Columns)
            if (column.SortMemberPath.Length > 0 && model.Settings.HiddenColumns.Contains(column.SortMemberPath))
                column.Visibility = Visibility.Collapsed;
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
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await model.Start();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (model.Busy)
        {
            e.Cancel = true;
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
        if (model.Idle && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths && Directory.Exists(paths[0]))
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
        if (sender is Button { ContextMenu: { } menu } button)
            OpenMenu(button, menu);
    }

    private void OpenMenu(FrameworkElement control, ContextMenu menu)
    {
        menu.PlacementTarget = control;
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

    private void Columns_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var column in ResultGrid.Columns.Where(column => column.SortMemberPath.Length > 0))
        {
            var toggle = new MenuItem { Header = column.Header, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible,
                StaysOpenOnClick = true };
            toggle.Click += (_, _) => column.Visibility = toggle.IsChecked ? Visibility.Visible : Visibility.Collapsed;
            menu.Items.Add(toggle);
        }
        OpenMenu((Button)sender, menu);
    }

    private void Results_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        model?.Highlight(ResultGrid.SelectedItems.OfType<ResultRow>());

    private void Results_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element &&
            ItemsControl.ContainerFromElement(ResultGrid, element) is DataGridRow { IsSelected: false } row)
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
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            model.ResultTab = 0;
            SearchBox.Focus();
            SearchBox.SelectAll();
            SearchBox.BringIntoView();
            e.Handled = true;
        }
        else if (ResultGrid.IsKeyboardFocusWithin && Keyboard.FocusedElement is not ButtonBase && e.Key == Key.Space)
        {
            model.RunCommand("ToggleRows");
            e.Handled = true;
        }
        else if (ResultGrid.IsKeyboardFocusWithin && Keyboard.FocusedElement is not ButtonBase &&
            e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && ResultGrid.SelectedItem is ResultRow row)
        {
            model.RunCommand("ToggleFolder", row);
            e.Handled = true;
        }
    }
}
