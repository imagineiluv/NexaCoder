using System;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Threading;
using NexaCoder.Desktop.Controls;
using NexaCoder.Desktop.ViewModels;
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

        const string Answer = "# Orders\n\n`Place` checks the stock **first**.\nThen it saves.\n\n1. one\n2. two\n   - inner `a`\n\n> a note\n> of two lines\n\n" +
            "```csharp\npublic int Add(int a)\n{\n    return a + 1; // more\n}\n```\n\n| Name | Meaning |\n|---|---:|\n| `Sku` | goods |\n| Count | *how many* |\n\n---\n\n| | |\n|---|---|\n\nThe end.\n\n```\nplain\n```\n";

        /// <summary>Only the blocks that changed are made again while an answer streams in; what is seen must be what the whole text gives.</summary>
        [Fact]
        public void An_answer_that_streamed_in_looks_like_one_shown_at_once() => OnUiThread(() =>
        {
            static string Look(MarkdownBox box) => XamlWriter.Save(box.Document);
            static MarkdownBox Whole(string text)
            {
                var box = new MarkdownBox { Markdown = text };
                box.Render();
                return box;
            }

            var streamed = new MarkdownBox();
            for (int length = 1; length <= Answer.Length; length++)
            {
                streamed.Markdown = Answer.Substring(0, length);
                streamed.Render();
                if (length % 9 == 0) Assert.Equal(Look(Whole(streamed.Markdown)), Look(streamed));
            }

            Assert.Equal(Look(Whole(Answer)), Look(streamed));

            // More text keeps the blocks before it, with what is selected in them.
            var first = streamed.Document.Blocks.FirstBlock;
            streamed.Selection.Select(first.ContentStart, first.ContentEnd);
            streamed.Markdown = Answer + "\nOne more.";
            streamed.Render();
            Assert.Same(first, streamed.Document.Blocks.FirstBlock);
            Assert.Equal("Orders", streamed.Selection.Text);

            // Another text, a shorter one and none
            foreach (var text in new[] { "Something else.\n\nThe end.", "Something else." })
            {
                streamed.Markdown = text;
                streamed.Render();
                Assert.Equal(Look(Whole(text)), Look(streamed));
            }

            streamed.Markdown = "";
            streamed.Render();
            Assert.Equal("", new TextRange(streamed.Document.ContentStart, streamed.Document.ContentEnd).Text.Trim());
        });

        [Fact]
        public void Text_that_streams_in_is_added_at_the_end() => OnUiThread(() =>
        {
            var box = new GrowingTextBox();
            int whole = 0;
            box.TextChanged += (_, e) => whole += e.Changes.Any(c => c.RemovedLength > 0) ? 1 : 0;
            var text = "";
            for (int i = 0; i < 40; i++)
            {
                box.GrowingText = text += "line " + i + "\n";
                Wait(TimeSpan.FromMilliseconds(10));
            }

            WaitFor(() => box.Text == text);
            Assert.Equal(0, whole);

            box.GrowingText = "other";
            WaitFor(() => box.Text == "other");
        });

        /// <summary>A slow screen is drawn less often, so that keys get their turn; the last text is always shown.</summary>
        [Fact]
        public void What_streams_in_is_shown_at_a_pace() => OnUiThread(() =>
        {
            int latest = 0, seen = 0, times = 0;
            var busy = System.Diagnostics.Stopwatch.StartNew();
            busy.Reset();
            var pace = new RenderPace(Dispatcher.CurrentDispatcher, () =>
            {
                times++;
                seen = latest;
                busy.Start();
                Thread.Sleep(100);
                busy.Stop();
            });
            var all = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 1; i <= 60; i++)
            {
                latest = i;
                pace.Request();
                Wait(TimeSpan.FromMilliseconds(15));
            }

            WaitFor(() => seen == 60);
            Assert.InRange(times, 2, 12);
            Assert.True(busy.Elapsed.TotalMilliseconds < all.Elapsed.TotalMilliseconds * 0.6, $"{busy.Elapsed} of {all.Elapsed}");
        });

        [Theory]
        [InlineData("")]
        [InlineData("\n \n")]
        [InlineData("one")]
        [InlineData("\n\none\n\n two \nthree\n \n")]
        public void The_lines_of_the_reasoning_are_counted_as_they_come(string text)
        {
            var item = new ReasoningItem(expanded: false);
            foreach (var c in text) item.Append(c.ToString());
            int lines = item.Text.Length == 0 ? 0 : item.Text.Split('\n').Length;
            Assert.Equal(lines == 0 ? "Thinking..." : $"Thinking... ({lines} line{(lines == 1 ? "" : "s")}, click to show)", item.Header);
        }

        static void Wait(TimeSpan time)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = time };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        static void WaitFor(Func<bool> done)
        {
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (!done())
            {
                Assert.True(DateTime.UtcNow < limit, "It did not come.");
                Wait(TimeSpan.FromMilliseconds(20));
            }
        }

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
