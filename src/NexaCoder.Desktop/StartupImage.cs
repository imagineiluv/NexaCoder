using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Nexa.Startup
{
    // A native WPF surface avoids taking ownership of Application.MainWindow or changing shutdown mode.
    internal static class StartupImage
    {
        public static IDisposable? Show(string product) => Show(() =>
            System.Reflection.Assembly.GetEntryAssembly()?.GetManifestResourceStream("Nexa.Startup.jpg")
                ?? File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Splash", product + ".jpg")));

        internal static IDisposable? Show(Func<Stream> open)
        {
            try
            {
                using var stream = open();
                return Display(stream);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is NotSupportedException || error is FormatException || error is ArgumentException ||
                error is InvalidOperationException || error is System.Runtime.InteropServices.ExternalException ||
                error is System.ComponentModel.Win32Exception)
            {
                Trace.WriteLine("Splash: " + error.Message);
                return null;
            }
        }

        internal static IDisposable Display(Stream stream)
        {
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            frame.Freeze();
            var visual = new DrawingVisual();
            var area = SystemParameters.WorkArea;
            var scale = Math.Min(1, Math.Min(area.Width * 0.85 / frame.PixelWidth, area.Height * 0.85 / frame.PixelHeight));
            var width = frame.PixelWidth * scale;
            var height = frame.PixelHeight * scale;
            var dpi = VisualTreeHelper.GetDpi(visual);
            var parameters = new HwndSourceParameters("Nexa startup")
            {
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP
                ExtendedWindowStyle = 0x08000080, // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                Width = Math.Max(1, (int)Math.Round(width * dpi.DpiScaleX)),
                Height = Math.Max(1, (int)Math.Round(height * dpi.DpiScaleY)),
                PositionX = (int)Math.Round((area.Left + (area.Width - width) / 2) * dpi.DpiScaleX),
                PositionY = (int)Math.Round((area.Top + (area.Height - height) / 2) * dpi.DpiScaleY)
            };
            var source = new HwndSource(parameters);
            try
            {
                using (var drawing = visual.RenderOpen())
                    drawing.DrawImage(frame, new Rect(0, 0, width, height));
                source.RootVisual = visual;
                ShowWindow(source.Handle, 4); // SW_SHOWNOACTIVATE
                visual.Dispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
                return source;
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr handle, int command);
    }
}
