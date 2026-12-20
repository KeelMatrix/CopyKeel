using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task Menu_buttons_toggle_without_invoking_commands_or_changing_columns() => Scenario(async test =>
    {
        PrepareWorkflow(test);
        await CompareFixture(test.Model);
        var window = test.Window;
        var columns = window.ResultGrid.Columns.Select(column => column.Visibility).ToArray();
        var selected = test.Model.ActiveProfile;
        foreach (var button in new[] { window.ProfileMenuButton, window.ToolsMenuButton, window.ChecksMenuButton, window.ColumnsMenuButton })
        {
            button.BringIntoView();
            window.UpdateLayout();
            var menu = button.ContextMenu!;
            Click(button);
            await WaitFor(() => menu.IsOpen && menu.IsVisible);
            Assert.NotEmpty(menu.Items);
            Click(button);
            await WaitFor(() => !menu.IsOpen && !menu.IsVisible);

            Click(button);
            await WaitFor(() => menu.IsOpen && menu.IsVisible);
            // Move the test button under the virtual pointer without moving the user's mouse.
            var point = Mouse.GetPosition(button);
            button.RenderTransform = new TranslateTransform(point.X - 5, point.Y - 5);
            window.UpdateLayout();
            try
            {
                InputManager.Current.ProcessInput(Press(menu));
                Assert.False(menu.IsOpen, button.Name);
            }
            finally
            {
                button.ClearValue(UIElement.RenderTransformProperty);
                menu.IsOpen = false;
            }
            await WaitFor(() => !menu.IsVisible);
        }
        Assert.Same(selected, test.Model.ActiveProfile);
        Assert.Equal(columns, window.ResultGrid.Columns.Select(column => column.Visibility));
    });

    [Fact]
    public Task Clicking_an_expanded_choice_closes_it_without_changing_selection() => Scenario(async test =>
    {
        PrepareWorkflow(test);
        await CompareFixture(test.Model);
        var window = test.Window;
        foreach (var box in new[] { window.ModeBox, window.DepthBox, window.StatusFilter, window.ProfileBox })
        {
            await CheckChoice(box);
        }

        var settings = InspectDialogAsync(window, "Settings", dialog => CheckChoice(ById<ComboBox>(dialog, "Theme")));
        test.Model.RunCommand("Settings");
        await settings;
    });

    [Fact]
    public Task Closing_restore_depth_preserves_custom_input() => RestoreCase(async (_, window, vm) =>
    {
        vm.Depth = "17";
        await CheckChoice(window.DepthBox);
        Assert.Equal("17", vm.Depth);
        await CheckChoice(window.Modes);
    });

    private static async Task CheckChoice(ComboBox box)
    {
        box.BringIntoView();
        box.UpdateLayout();
        var selected = box.SelectedItem;
        box.IsDropDownOpen = true;
        await box.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        Assert.True(box.IsDropDownOpen);

        // A press inside the popup must still reach the option.
        var item = Assert.IsType<ComboBoxItem>(box.ItemContainerGenerator.ContainerFromIndex(0));
        var option = Press(item);
        item.RaiseEvent(option);
        Assert.False(option.Handled);
        Assert.True(box.IsDropDownOpen);

        var toggle = DesktopLayoutTests.Descendants(box).OfType<ToggleButton>().First();
        var press = Press(toggle);
        toggle.RaiseEvent(press);
        Assert.True(press.Handled);
        Assert.False(box.IsDropDownOpen);
        Assert.Same(selected, box.SelectedItem);
    }

    private static MouseButtonEventArgs Press(UIElement source) =>
        new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent, Source = source
        };
}
