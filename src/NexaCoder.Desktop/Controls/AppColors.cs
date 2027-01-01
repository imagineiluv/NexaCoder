using System;
using System.Linq;
using System.Windows;
using NexaFramework.Design.Wpf;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// The app's own colors (Palette.xaml) lie over those of the library's theme. While Windows high contrast is on they are
    /// taken away, also while the window is open: the colors the user chose in Windows show, for the controls through the
    /// theme and for the rest through its aliases (Theme.xaml).
    /// </summary>
    public static class AppColors
    {
        public static void Follow(ResourceDictionary resources)
        {
            var theme = resources.MergedDictionaries.SelectMany(d => d.MergedDictionaries).OfType<NexaTheme>().Single();
            // Swapped here, in the app's own list: a dictionary loaded from a file does not tell open windows about its changes.
            int last = resources.MergedDictionaries.Count - 1;
            var palette = resources.MergedDictionaries[last];
            var none = new ResourceDictionary();
            void Update(object? sender, EventArgs e)
            {
                var wanted = theme.IsHighContrast ? none : palette;
                if (resources.MergedDictionaries[last] != wanted) resources.MergedDictionaries[last] = wanted;
            }

            theme.Changed += Update;
            Update(null, EventArgs.Empty);
        }
    }
}
