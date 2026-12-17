using System;
using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// true, a non-null object, a non-empty string or collection, or a non-zero number: Visible; otherwise Collapsed.
    /// ConverterParameter "not" reverses it.
    /// </summary>
    public sealed class VisibleWhenConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            bool shown = value switch
            {
                null => false,
                bool b => b,
                string s => s.Length > 0,
                int n => n != 0,
                ICollection c => c.Count > 0,
                _ => true,
            };
            if (parameter as string == "not") shown = !shown;
            return shown ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
