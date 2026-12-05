using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DxvkManager
{
    /// <summary>True hides (Collapsed), false shows (Visible) — the opposite of BoolToVisibilityConverter.</summary>
    public class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return (value is bool b && b) ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
