using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What a key in the prompt costs in a long conversation.</summary>
    public class ChatLayoutTests
    {
        /// <summary>Stands for the messages; counts how often they are laid out.</summary>
        sealed class Messages : FrameworkElement
        {
            public double Needs { get; set; } = 5000;
            public int Times { get; private set; }

            protected override Size MeasureOverride(Size available)
            {
                Times++;
                return new Size(Math.Min(400, available.Width), Needs);
            }
        }

        /// <summary>The list for "/" takes room above the prompt, and the conversation gets less: with a bar that comes and goes, all of it was laid out twice for each key.</summary>
        [Fact]
        public void A_new_height_does_not_lay_out_the_conversation_again() => OnUiThread(() =>
        {
            var (messages, viewer) = Conversation();
            Layout(viewer, 800, 600);
            var bar = (ScrollBar)viewer.Template.FindName("PART_VerticalScrollBar", viewer);
            var track = (Track)bar.Template.FindName("PART_Track", bar);
            Assert.Equal(Visibility.Visible, track.Visibility);

            int before = messages.Times;
            foreach (var height in new[] { 320.0, 480, 600, 560 }) Layout(viewer, 800, height);
            Assert.Equal(before, messages.Times);
            Assert.Equal(560, viewer.ViewportHeight);

            // Another width does need it.
            Layout(viewer, 700, 560);
            Assert.Equal(before + 1, messages.Times);

            // When all fits there is no bar to be seen, and the text does not move when there is one.
            var width = viewer.ViewportWidth;
            messages.Needs = 100;
            messages.InvalidateMeasure();
            Layout(viewer, 700, 560);
            Assert.Equal(Visibility.Hidden, track.Visibility);
            Assert.Equal(width, viewer.ViewportWidth);
        });

        /// <summary>With the settings and the look of the window.</summary>
        static (Messages, ScrollViewer) Conversation()
        {
            var xaml = File.ReadAllText(Path.Combine(EvalTaskTests.RepoRoot(), "src", "NexaCoder.Desktop", "MainWindow.xaml"));
            var feed = Regex.Match(xaml, "<ScrollViewer x:Name=\"FeedScroll\"[^>]*VerticalScrollBarVisibility=\"(?<v>\\w+)\"[^>]*HorizontalScrollBarVisibility=\"(?<h>\\w+)\"");
            Assert.True(feed.Success);
            static ScrollBarVisibility Of(Group g) => (ScrollBarVisibility)Enum.Parse(typeof(ScrollBarVisibility), g.Value);
            var messages = new Messages();
            var viewer = new ScrollViewer { VerticalScrollBarVisibility = Of(feed.Groups["v"]), HorizontalScrollBarVisibility = Of(feed.Groups["h"]), Content = messages };
            viewer.Resources = (ResourceDictionary)Application.LoadComponent(new Uri("/nexacoder-desktop;component/Theme.xaml", UriKind.Relative));
            return (messages, viewer);
        }

        static void Layout(UIElement element, double width, double height)
        {
            element.Measure(new Size(width, height));
            element.Arrange(new Rect(0, 0, width, height));
            element.UpdateLayout();
        }

        static void OnUiThread(Action test)
        {
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    test();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
        }
    }
}
