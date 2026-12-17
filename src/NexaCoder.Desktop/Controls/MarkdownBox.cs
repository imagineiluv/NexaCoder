using System;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// Shows markdown as a read-only rich text document: formatted, and selectable and copyable like text.
    /// The mouse wheel scrolls the conversation, not this box.
    /// </summary>
    public sealed class MarkdownBox : RichTextBox
    {
        public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
            nameof(Markdown), typeof(string), typeof(MarkdownBox), new PropertyMetadata("", (d, _) => ((MarkdownBox)d).RenderSoon()));

        /// <summary>
        /// While an answer streams in, the text changes many times a second and every render rebuilds the whole document.
        /// Renders run at most this often; the last change is always rendered.
        /// </summary>
        static readonly TimeSpan RenderInterval = TimeSpan.FromMilliseconds(120);

        DispatcherTimer? _renderTimer;
        DateTime _lastRender = DateTime.MinValue;

        public MarkdownBox()
        {
            IsReadOnly = true;
            IsReadOnlyCaretVisible = false;
            BorderThickness = new Thickness(0);
            Background = Brushes.Transparent;
            Padding = new Thickness(0);
            FocusVisualStyle = null;
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Document = new FlowDocument { PagePadding = new Thickness(0) };
        }

        public string Markdown
        {
            get => (string)GetValue(MarkdownProperty);
            set => SetValue(MarkdownProperty, value);
        }

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            if (e.Handled) return;
            e.Handled = true;
            if (VisualTreeHelper.GetParent(this) is UIElement parent)
            {
                parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = this });
            }
        }

        void RenderSoon()
        {
            var wait = RenderInterval - (DateTime.UtcNow - _lastRender);
            if (wait <= TimeSpan.Zero)
            {
                Render();
                return;
            }

            if (_renderTimer is null)
            {
                _renderTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
                _renderTimer.Tick += (_, _) =>
                {
                    _renderTimer!.Stop();
                    Render();
                };
            }

            if (!_renderTimer.IsEnabled)
            {
                _renderTimer.Interval = wait;
                _renderTimer.Start();
            }
        }

        Brush Resource(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

        void Render()
        {
            _lastRender = DateTime.UtcNow;
            var text = Resource("TextBrush", Brushes.Gainsboro);
            var muted = Resource("MutedBrush", Brushes.Gray);
            var element = Resource("ElementBrush", Brushes.DimGray);
            var heading = Resource("AccentBrush", Brushes.MediumPurple);
            var code = Resource("SuccessBrush", Brushes.LightGreen);
            var marker = Resource("PrimaryBrush", Brushes.SandyBrown);
            var border = Resource("BorderBrush", Brushes.Gray);

            var doc = new FlowDocument
            {
                PagePadding = new Thickness(0),
                FontFamily = FontFamily,
                FontSize = FontSize,
                Foreground = text,
                TextAlignment = TextAlignment.Left,
            };

            foreach (var block in MarkdownParser.Parse(Markdown))
            {
                switch (block.Kind)
                {
                    case MdBlockKind.Heading:
                        var h = new Paragraph { Margin = new Thickness(0, 6, 0, 6), FontWeight = FontWeights.Bold, Foreground = heading };
                        AddInlines(h, block.Text, element, code);
                        doc.Blocks.Add(h);
                        break;
                    case MdBlockKind.Code:
                    case MdBlockKind.Table:
                        var pre = new Paragraph
                        {
                            Margin = new Thickness(0, 2, 0, 10),
                            Padding = new Thickness(12, 8, 12, 8),
                            Background = block.Kind == MdBlockKind.Code ? element : null,
                            BorderBrush = block.Kind == MdBlockKind.Table ? border : null,
                            BorderThickness = block.Kind == MdBlockKind.Table ? new Thickness(1, 0, 0, 0) : new Thickness(0),
                        };
                        AddLines(pre, block.Text);
                        doc.Blocks.Add(pre);
                        break;
                    case MdBlockKind.ListItem:
                        var li = new Paragraph { Margin = new Thickness(16 * block.Level, 0, 0, 3), TextIndent = 0 };
                        li.Inlines.Add(new Run(block.Marker + " ") { Foreground = marker });
                        AddInlines(li, block.Text, element, code);
                        doc.Blocks.Add(li);
                        break;
                    case MdBlockKind.Quote:
                        var quote = new Paragraph
                        {
                            Margin = new Thickness(0, 0, 0, 8),
                            Padding = new Thickness(10, 0, 0, 0),
                            BorderBrush = border,
                            BorderThickness = new Thickness(2, 0, 0, 0),
                            Foreground = muted,
                        };
                        AddInlines(quote, block.Text, element, code);
                        doc.Blocks.Add(quote);
                        break;
                    case MdBlockKind.Rule:
                        doc.Blocks.Add(new Paragraph { Margin = new Thickness(0, 4, 0, 10), BorderBrush = border, BorderThickness = new Thickness(0, 0, 0, 1), FontSize = 2 });
                        break;
                    default:
                        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                        AddInlines(p, block.Text, element, code);
                        doc.Blocks.Add(p);
                        break;
                }
            }

            // No space under the last block, so the answer lines up with what follows.
            if (doc.Blocks.LastBlock is Block last) last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
            Document = doc;
        }

        static void AddLines(Paragraph paragraph, string text)
        {
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) paragraph.Inlines.Add(new LineBreak());
                paragraph.Inlines.Add(new Run(lines[i]));
            }
        }

        static void AddInlines(Paragraph paragraph, string text, Brush codeBackground, Brush codeForeground)
        {
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) paragraph.Inlines.Add(new LineBreak());
                foreach (var span in MarkdownParser.ParseInline(lines[i]))
                {
                    paragraph.Inlines.Add(span.Kind switch
                    {
                        MdSpanKind.Code => (Inline)new Run(span.Text) { Background = codeBackground, Foreground = codeForeground },
                        MdSpanKind.Bold => new Bold(new Run(span.Text)),
                        MdSpanKind.Italic => new Italic(new Run(span.Text)),
                        _ => new Run(span.Text),
                    });
                }
            }
        }
    }
}
