using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// Stacks the messages of a conversation. Those in view are laid out at once, the others a few at a time while nothing else is to be
    /// done: until then they keep the height they had at the last width, or get a guessed one. Laying out a whole long conversation for
    /// each new width of the window, or when it is opened, takes seconds.
    /// The scroll position moves along when a message above the view turns out higher or lower, so what is read stays where it is.
    /// The steps of a message and the lines of a diff are in such a panel too, inside that of the conversation.
    /// </summary>
    public sealed class ChatPanel : Panel
    {
        /// <summary>Set on the scroll viewer around the panel: the view stays at the end of the conversation.</summary>
        public static readonly DependencyProperty FollowsEndProperty = DependencyProperty.RegisterAttached("FollowsEnd", typeof(bool), typeof(ChatPanel), new PropertyMetadata(false));

        public static bool GetFollowsEnd(DependencyObject viewer) => (bool)viewer.GetValue(FollowsEndProperty);
        public static void SetFollowsEnd(DependencyObject viewer, bool value) => viewer.SetValue(FollowsEndProperty, value);

        static readonly DependencyProperty SlotProperty = DependencyProperty.RegisterAttached("Slot", typeof(Slot), typeof(ChatPanel));

        /// <summary>The place of a message.</summary>
        sealed class Slot
        {
            /// <summary>The width it was laid out for; not a number before that.</summary>
            public double Width = double.NaN;
            public double Height = double.NaN;
        }

        const double Around = 200;          // laid out above and below the view, for the next turn of the wheel
        const double UnknownView = 1200;    // before the first layout
        static readonly TimeSpan Share = TimeSpan.FromMilliseconds(30);     // for those out of view, then keys get their turn
        static readonly TimeSpan Settled = TimeSpan.FromMilliseconds(200);  // the window is no longer being resized

        readonly DispatcherTimer _timer;
        ScrollViewer? _viewer;
        bool _isInner; // in a message
        double _width = double.NaN;
        bool _continue;

        public ChatPanel()
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                _continue = true;
                InvalidateMeasure();
            };
            Loaded += (_, _) => Attach();
            Unloaded += (_, _) =>
            {
                _timer.Stop();
                if (_viewer is not null) _viewer.ScrollChanged -= OnScrolled;
                _viewer = null;
            };
        }

        /// <summary>The messages that are not laid out for the width of the panel yet.</summary>
        internal int Waiting { get; private set; }

        void Attach()
        {
            if (_viewer is not null) return;
            _isInner = false;
            for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is ChatPanel) _isInner = true;
                if (parent is not ScrollViewer viewer) continue;
                _viewer = viewer;
                viewer.ScrollChanged += OnScrolled;
                return;
            }
        }

        void OnScrolled(object sender, ScrollChangedEventArgs e)
        {
            // Scroll viewers inside the messages raise it too.
            if (ReferenceEquals(e.OriginalSource, _viewer) && Waiting > 0 && (e.VerticalChange != 0 || e.ViewportHeightChange != 0)) InvalidateMeasure();
        }

        static Slot SlotOf(UIElement child)
        {
            if (child.GetValue(SlotProperty) is Slot slot) return slot;
            slot = new Slot();
            child.SetValue(SlotProperty, slot);
            return slot;
        }

        protected override Size MeasureOverride(Size available)
        {
            Attach();
            var children = InternalChildren;
            bool isNew = !available.Width.Equals(_width);
            _width = available.Width;
            bool goOn = _continue;
            _continue = false;

            var slots = new Slot[children.Count];
            var before = new double[children.Count];
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = SlotOf(children[i]);
                before[i] = slots[i].Height;
            }

            double top = 0;
            bool follows = _viewer is not null && GetFollowsEnd(_viewer);
            if (_viewer is null)
            {
                for (int i = 0; i < slots.Length; i++) LayOut(i);
            }
            else
            {
                double view = _viewer.ViewportHeight > 0 ? _viewer.ViewportHeight : UnknownView;
                if (_viewer.IsAncestorOf(this)) top = -TranslatePoint(new Point(), _viewer).Y;
                int first = slots.Length, last = slots.Length - 1;
                if (follows)
                {
                    for (double height = 0; first > 0 && height < view + Around;) height += LayOut(--first);
                }
                else
                {
                    double y = 0;
                    for (first = 0; first < slots.Length - 1 && y + Known(first) <= top; first++) y += Known(first);
                    double above = top - y;
                    last = first - 1;
                    for (double height = -above; last < slots.Length - 1 && height < view + Around;) height += LayOut(++last);
                    for (double height = above; first > 0 && height < Around;) height += LayOut(--first);
                }

                if (goOn)
                {
                    // Away from the view in both directions
                    var time = Stopwatch.StartNew();
                    for (int up = first - 1, down = last + 1; (up >= 0 || down < slots.Length) && time.Elapsed < Share;)
                    {
                        while (up >= 0 && !IsWaiting(up)) up--;
                        while (down < slots.Length && !IsWaiting(down)) down++;
                        if (up >= 0) LayOut(up--);
                        if (down < slots.Length && time.Elapsed < Share) LayOut(down++);
                    }
                }
            }

            // Those that changed themselves are laid out in any case; the rest keeps its height.
            Waiting = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                if (!double.IsNaN(slots[i].Width) && (slots[i].Width.Equals(_width) || !children[i].IsMeasureValid)) LayOut(i);
                else Waiting++;
            }

            var known = slots.Where(s => !double.IsNaN(s.Width)).ToList();
            double guess = known.Count > 0 ? known.Average(s => s.Height) : 100;
            double whole = 0, widest = 0, old = 0, moved = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                if (double.IsNaN(slots[i].Height)) slots[i].Height = guess;
                whole += slots[i].Height;
                widest = Math.Max(widest, children[i].DesiredSize.Width);
                if (double.IsNaN(before[i])) continue;
                old += before[i];
                if (old <= top) moved += slots[i].Height - before[i];
            }

            // When all of a message is above the view, the panel around it sees to that.
            if (_isInner && old <= top) moved = 0;
            if (moved != 0 && !follows) _viewer?.ScrollToVerticalOffset(_viewer.VerticalOffset + moved);
            if (Waiting > 0 && (isNew || !_timer.IsEnabled))
            {
                _timer.Stop();
                _timer.Interval = isNew ? Settled : TimeSpan.FromMilliseconds(1);
                _timer.Start();
            }

            return new Size(double.IsInfinity(_width) ? widest : Math.Min(widest, _width), whole);

            double Known(int i) => double.IsNaN(slots[i].Height) ? 0 : slots[i].Height;

            bool IsWaiting(int i) => !slots[i].Width.Equals(_width);

            double LayOut(int i)
            {
                children[i].Measure(new Size(_width, double.PositiveInfinity));
                slots[i].Width = _width;
                return slots[i].Height = children[i].DesiredSize.Height;
            }
        }

        protected override Size ArrangeOverride(Size final)
        {
            double y = 0;
            foreach (UIElement child in InternalChildren)
            {
                var slot = SlotOf(child);
                if (!double.IsNaN(slot.Width)) child.Arrange(new Rect(0, y, slot.Width.Equals(_width) ? final.Width : Math.Max(slot.Width, child.DesiredSize.Width), slot.Height));
                if (!double.IsNaN(slot.Height)) y += slot.Height;
            }

            return final;
        }
    }
}
