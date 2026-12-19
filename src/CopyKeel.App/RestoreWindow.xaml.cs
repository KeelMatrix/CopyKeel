using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal partial class RestoreWindow : Window
{
    private readonly RestoreViewModel model;

    internal RestoreWindow(Window owner, MainViewModel host, LocalState state)
    {
        InitializeComponent();
        Owner = owner;
        model = new(this, host, state);
        DataContext = model;
        model.PropertyChanged += (_, args) =>
        {
            if (string.IsNullOrEmpty(args.PropertyName)) UpdateFind();
        };
        UpdateFind();
        Ambient.Attach(Results, EmptyGuide);
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        Loaded += (_, _) => FromPath.Focus();
        Closed += (_, _) => model.CancelFilter();
    }

    private void UpdateFind()
    {
        if (!model.HasResults && !model.Finished)
        {
            Find.SetResourceReference(BackgroundProperty, "KeelAccent");
            Find.SetResourceReference(ForegroundProperty, "KeelAccentForeground");
            Find.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            Find.ClearValue(BackgroundProperty);
            Find.ClearValue(ForegroundProperty);
            Find.ClearValue(FontWeightProperty);
        }
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (model.Idle) return;
        e.Cancel = true;
        if (model.Host.Commands["Cancel"].CanExecute(null) &&
            new Dialogs(this).Confirm("Stop this operation?", "Already restored files will stay in place. " +
                "The window will remain open so you can check the result.", "Stop operation"))
            model.Host.RunCommand("Cancel");
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void Back(object sender, RoutedEventArgs e) => model.ReturnToResults();
    private void ClearSearch(object sender, RoutedEventArgs e) => model.ClearFilter();
    private void PathDrag(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void PathDrop(object sender, DragEventArgs e)
    {
        if (model.Idle && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
        {
            if (sender == FromPath) model.Source = paths[0];
            else model.Target = paths[0];
        }
        e.Handled = true;
    }

    private void Sort(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (!model.Idle || !model.Ready || !Enum.TryParse<ResultField>(e.Column.SortMemberPath, out var field)) return;
        var reverse = e.Column.SortDirection == ListSortDirection.Ascending;
        foreach (var column in Results.Columns)
            column.SortDirection = column == e.Column ? (reverse ? ListSortDirection.Descending : ListSortDirection.Ascending) : null;
        model.Sort(field, reverse);
    }

    private void Highlight(object sender, SelectionChangedEventArgs e) =>
        model.Highlight(Results.SelectedItems.Cast<RestoreRow>());

    private void OpenRow(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject child &&
            ItemsControl.ContainerFromElement(Results, child) is DataGridRow { Item: RestoreRow row })
            Activate(row);
    }

    private void Activate(RestoreRow row)
    {
        if (row.CanBrowse) model.Commands["Expand"].Execute(row);
        else if (row.ShowReview) model.Commands["ReviewRow"].Execute(row);
        else if (row.NeedsScan) model.Commands["Scan"].Execute(null);
    }

    private void WindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!model.Idle) model.Host.RunCommand("Cancel");
            else if (SearchBox.IsKeyboardFocusWithin) model.ClearFilter();
            else return;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && SearchBox.IsVisible)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (e.OriginalSource is DependencyObject child && (child == Results || Results.IsAncestorOf(child)) &&
                 Keyboard.Modifiers == ModifierKeys.None && child is not ButtonBase)
        {
            if (e.Key == Key.Space) model.ToggleChecks();
            else if (e.Key == Key.Enter && Results.CurrentItem is RestoreRow row) Activate(row);
            else return;
        }
        else return;
        e.Handled = true;
    }
}
