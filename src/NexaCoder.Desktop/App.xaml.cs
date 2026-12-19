using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop
{
    /// <summary>
    /// nexacoder-desktop [folder] [-c]: opens the folder (default: the last one used); -c continues its newest session.
    /// -C/--root &lt;folder&gt; works as in nexacoder.exe.
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            DispatcherUnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                Log(args.Exception);
                args.SetObserved();
            };
            TextCopy.Register();

            // web.search.provider "google" searches in Edge, which only this app has.
            NexaCoder.Tools.WebTools.Browser = new EdgeGoogleSearch();

            string? folder = null;
            bool continueLatest = false;
            for (int i = 0; i < e.Args.Length; i++)
            {
                var arg = e.Args[i];
                if (arg is "-c" or "--continue") continueLatest = true;
                else if (arg is "-C" or "--root" && i + 1 < e.Args.Length) folder = e.Args[++i];
                else if (!arg.StartsWith("-", StringComparison.Ordinal)) folder = arg;
            }

            var window = new MainWindow(folder, continueLatest);
            MainWindow = window;
            window.Show();

            // Loading Roslyn for the first C# code block takes a few hundred milliseconds: do it now, off the UI thread.
            Task.Run(() => CodeHighlighter.Highlight("csharp", "class A { void M() { } }"));
        }

        void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            var path = Log(e.Exception);
            MessageBox.Show(
                $"{e.Exception.Message}\n\nNexaCoder keeps running; the details are in {path ?? "(could not write the log)"}.",
                "NexaCoder: unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        }

        /// <summary>Appends the error to ~/.nexacoder/desktop-errors.log; returns its path, or null when it could not be written.</summary>
        static string? Log(Exception exception)
        {
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(DesktopSettings.DefaultPath)!, "desktop-errors.log");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {exception}\n\n");
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
