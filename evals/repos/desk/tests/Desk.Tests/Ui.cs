using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Threading;

namespace Desk.Tests
{
    /// <summary>Runs a test on a thread that can have windows. They are shown outside of the screen.</summary>
    static class Ui
    {
        const int Outside = -20000;
        static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
        static readonly Lazy<Dispatcher> WpfThread = new(StartWpf);
        static volatile ExceptionDispatchInfo? _ended;

        /// <summary>For WPF: one thread for all tests, with the resources of App.xaml.</summary>
        public static void Wpf(Action test)
        {
            var operation = WpfThread.Value.InvokeAsync(test);
            var done = ((IAsyncResult)operation.Task).AsyncWaitHandle;
            var started = DateTime.UtcNow;
            while (!done.WaitOne(50))
            {
                // App.xaml opens a window too. When that throws, the thread ends, and nothing runs on it any more.
                _ended?.Throw();
                if (DateTime.UtcNow - started > Limit) throw new TimeoutException("The window did not come back within 30 seconds.");
            }

            operation.Task.GetAwaiter().GetResult();
        }

        /// <summary>For Windows Forms: a thread for each test.</summary>
        public static void Forms(Action test)
        {
            ExceptionDispatchInfo? failed = null;
            var thread = new Thread(() =>
            {
                System.Windows.Forms.Control.CheckForIllegalCrossThreadCalls = true;
                try { test(); }
                catch (Exception e) { failed = ExceptionDispatchInfo.Capture(e); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!thread.Join(Limit)) throw new TimeoutException("The form did not come back within 30 seconds.");
            failed?.Throw();
        }

        public static T Show<T>(T window, double width, double height) where T : System.Windows.Window
        {
            window.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
            (window.Left, window.Top, window.Width, window.Height) = (Outside, Outside, width, height);
            window.ShowInTaskbar = window.ShowActivated = false;
            window.Show();
            Settle();
            return window;
        }

        public static T Show<T>(T form) where T : System.Windows.Forms.Form
        {
            form.StartPosition = System.Windows.Forms.FormStartPosition.Manual;
            form.Location = new System.Drawing.Point(Outside, Outside);
            form.ShowInTaskbar = false;
            form.Show();
            System.Windows.Forms.Application.DoEvents();
            return form;
        }

        /// <summary>Lets WPF finish bindings and layout.</summary>
        public static void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        /// <summary>The elements of a type below this one, as they are on the screen.</summary>
        public static IEnumerable<T> All<T>(System.Windows.DependencyObject from) where T : System.Windows.DependencyObject
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(from); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(from, i);
                if (child is T found) yield return found;
                foreach (var below in All<T>(child)) yield return below;
            }
        }

        static Dispatcher StartWpf()
        {
            Dispatcher? dispatcher = null;
            ExceptionDispatchInfo? failed = null;
            using var started = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                try { new Desk.Wpf.App { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown }.InitializeComponent(); }
                catch (Exception e) { failed = ExceptionDispatchInfo.Capture(e); }
                dispatcher = Dispatcher.CurrentDispatcher;
                started.Set();
                if (failed is not null) return;
                try { Dispatcher.Run(); }
                catch (Exception e) { _ended = ExceptionDispatchInfo.Capture(e); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            started.Wait();
            failed?.Throw();
            return dispatcher!;
        }
    }
}
