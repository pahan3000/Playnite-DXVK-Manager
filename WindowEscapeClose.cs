using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DxvkManager
{
    /// <summary>Lets the Esc key close one of the extension's windows.</summary>
    internal static class WindowEscapeClose
    {
        public static void Attach(Window window)
        {
            if (window == null) return;
            window.PreviewKeyDown += (sender, e) =>
            {
                if (e.Handled) return;
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
                if (EscapeBelongsToFocusedControl(Keyboard.FocusedElement as DependencyObject)) return;

                e.Handled = true;
                window.Close();
            };
        }

        /// <summary>Esc must still close an open drop-down, and must not close the window while a shortcut is being recorded.</summary>
        private static bool EscapeBelongsToFocusedControl(DependencyObject focused)
        {
            for (var node = focused; node != null; node = ParentOf(node))
            {
                var element = node as FrameworkElement;
                if (element != null &&
                    (element.Name == "PlayniteMenuHotkeyCapture" || element.Name == "GlobalSettingsHotkeyCapture"))
                    return true;

                var combo = node as ComboBox;
                if (combo != null && combo.IsDropDownOpen) return true;
            }
            return false;
        }

        private static DependencyObject ParentOf(DependencyObject node)
        {
            DependencyObject parent = null;
            try
            {
                if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
                    parent = VisualTreeHelper.GetParent(node);
            }
            catch { }
            return parent ?? LogicalTreeHelper.GetParent(node);
        }
    }
}
