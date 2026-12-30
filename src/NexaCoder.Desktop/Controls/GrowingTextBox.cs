using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// A text box for text that streams in, such as the model's reasoning: what is new is added at the end, a few times a second.
    /// Setting the whole text for each piece laid all of it out again, and with a long one the window took no keys for seconds.
    /// </summary>
    public sealed class GrowingTextBox : TextBox
    {
        public static readonly DependencyProperty GrowingTextProperty = DependencyProperty.Register(
            nameof(GrowingText), typeof(string), typeof(GrowingTextBox), new PropertyMetadata("", (d, _) => ((GrowingTextBox)d)._pace.Request()));

        readonly RenderPace _pace;

        public GrowingTextBox()
        {
            IsUndoEnabled = false;
            _pace = new RenderPace(Dispatcher, Show);
        }

        public string GrowingText
        {
            get => (string)GetValue(GrowingTextProperty);
            set => SetValue(GrowingTextProperty, value);
        }

        void Show()
        {
            var text = GrowingText ?? "";
            var shown = Text;
            if (text.Length > shown.Length && shown.Length > 0 && text.StartsWith(shown, StringComparison.Ordinal)) AppendText(text.Substring(shown.Length));
            else if (text != shown) Text = text;
        }
    }

    /// <summary>
    /// Shows text that changes many times a second at most every 120 ms, and on a slow PC for at most a third of the time, so that keys and the
    /// mouse get their turn. The last change is always shown.
    /// </summary>
    sealed class RenderPace
    {
        static readonly TimeSpan Shortest = TimeSpan.FromMilliseconds(120);

        readonly Dispatcher _dispatcher;
        readonly Action _show;
        DispatcherTimer? _timer;
        DateTime _last = DateTime.MinValue;
        TimeSpan _cost;

        public RenderPace(Dispatcher dispatcher, Action show)
        {
            _dispatcher = dispatcher;
            _show = show;
        }

        /// <summary>The text changed: it is shown now, or once the pause since the last time is over.</summary>
        public void Request()
        {
            var pause = TimeSpan.FromTicks(Math.Max(Shortest.Ticks, _cost.Ticks * 2));
            var wait = pause - (DateTime.UtcNow - _last);
            if (wait <= TimeSpan.Zero)
            {
                Show();
                return;
            }

            if (_timer is null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
                _timer.Tick += (_, _) =>
                {
                    _timer!.Stop();
                    Show();
                };
            }

            if (_timer.IsEnabled) return;
            _timer.Interval = wait;
            _timer.Start();
        }

        void Show()
        {
            var started = _last = DateTime.UtcNow;
            _show();

            // The layout comes after this and takes most of the time.
            _dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                _last = DateTime.UtcNow;
                _cost = _last - started;
            }));
        }
    }
}
