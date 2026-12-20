using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CopyKeel.App;

internal static class DropDowns
{
    internal static void RegisterComboBoxes() =>
        EventManager.RegisterClassHandler(typeof(ComboBox), Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(ComboPressed));

    private static void ComboPressed(object sender, MouseButtonEventArgs e)
    {
        var box = (ComboBox)sender;
        // The list lives in a separate visual tree. Leave item and scrollbar clicks alone.
        if (e.ChangedButton != MouseButton.Left || !box.IsDropDownOpen ||
            e.OriginalSource is not Visual child || !box.IsAncestorOf(child)) return;

        e.Handled = true;
        box.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
    }

    internal static void Attach(Button button)
    {
        var menu = button.ContextMenu!;
        // WPF dismisses a captured menu on mouse-down, before the owner's Click on
        // mouse-up. Consume that press first so it cannot immediately reopen the menu.
        menu.Opened += (_, _) => InputManager.Current.PreProcessInput += BeforePress;
        menu.Closed += (_, _) => InputManager.Current.PreProcessInput -= BeforePress;

        void BeforePress(object sender, PreProcessInputEventArgs e)
        {
            if (e.StagingItem.Input is MouseButtonEventArgs { ChangedButton: MouseButton.Left } mouse &&
                mouse.RoutedEvent == Mouse.PreviewMouseDownEvent && menu.IsOpen &&
                new Rect(button.RenderSize).Contains(mouse.GetPosition(button)))
            {
                e.Cancel();
                menu.IsOpen = false;
            }
        }
    }
}
