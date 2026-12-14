using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CopyKeel.App;

public sealed class ComparisonRowsPresenter : DataGridRowsPresenter
{
    protected override void OnIsItemsHostChanged(bool oldIsItemsHost, bool newIsItemsHost)
    {
        base.OnIsItemsHostChanged(oldIsItemsHost, newIsItemsHost);
        if (newIsItemsHost)
            LayoutUpdated += UpdateEmptyWidth;
        else
            LayoutUpdated -= UpdateEmptyWidth;
    }

    private void UpdateEmptyWidth(object? sender, EventArgs e)
    {
        // An empty table has no rows to measure. Use the visible headers, including any resize.
        var width = ItemsControl.GetItemsOwner(this) is DataGrid { HasItems: false } table
            ? table.Columns.Where(column => column.Visibility == Visibility.Visible).Sum(column => column.ActualWidth)
            : 0;
        if (MinWidth != width)
            MinWidth = width;
    }
}
