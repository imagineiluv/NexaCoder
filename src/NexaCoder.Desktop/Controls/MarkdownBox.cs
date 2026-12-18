using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// Shows markdown as a read-only rich text document: formatted, and selectable and copyable like text.
    /// Code blocks are colored by their language and have a copy button. The mouse wheel scrolls the conversation, not this box.
    /// </summary>
    public sealed class MarkdownBox : RichTextBox
    {
        static readonly TimeSpan CopiedFor = TimeSpan.FromSeconds(1.5);

        /// <summary>The colors of the code blocks in the last render, so a render while an answer streams in colors only the block that changed.</summary>
        Dictionary<string, IReadOnlyList<CodeToken>> _highlights = new();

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

            // The copy buttons of code blocks are part of the document; without this they would be disabled.
            IsDocumentEnabled = true;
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

            var colors = CodeColors();
            var highlights = new Dictionary<string, IReadOnlyList<CodeToken>>();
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
                        doc.Blocks.Add(CodeBlock(block, element, muted, colors, highlights));
                        break;
                    case MdBlockKind.Table:
                        var table = new Paragraph
                        {
                            Margin = new Thickness(0, 2, 0, 10),
                            Padding = new Thickness(12, 8, 12, 8),
                            BorderBrush = border,
                            BorderThickness = new Thickness(1, 0, 0, 0),
                        };
                        AddLines(table, block.Text);
                        doc.Blocks.Add(table);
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
            _highlights = highlights;
        }

        // ---- code blocks -----------------------------------------------------------------

        Dictionary<CodeTokenKind, Brush> CodeColors()
        {
            var colors = new Dictionary<CodeTokenKind, Brush>();
            void Set(CodeTokenKind kind, string key)
            {
                if (TryFindResource(key) is Brush brush) colors[kind] = brush;
            }

            Set(CodeTokenKind.Keyword, "CodeKeywordBrush");
            Set(CodeTokenKind.Type, "CodeTypeBrush");
            Set(CodeTokenKind.Method, "CodeMethodBrush");
            Set(CodeTokenKind.String, "CodeStringBrush");
            Set(CodeTokenKind.Number, "CodeNumberBrush");
            Set(CodeTokenKind.Comment, "CodeCommentBrush");
            Set(CodeTokenKind.Preprocessor, "CodePreprocessorBrush");
            Set(CodeTokenKind.Property, "CodePropertyBrush");
            Set(CodeTokenKind.Variable, "CodeVariableBrush");
            Set(CodeTokenKind.Added, "SuccessBrush");
            Set(CodeTokenKind.Removed, "ErrorBrush");
            Set(CodeTokenKind.Hunk, "InfoBrush");
            return colors;
        }

        /// <summary>A code block: a line with its language and a copy button, then the code in color, on one background.</summary>
        Block CodeBlock(MdBlock block, Brush background, Brush muted, Dictionary<CodeTokenKind, Brush> colors,
            Dictionary<string, IReadOnlyList<CodeToken>> highlights)
        {
            var code = block.Text;
            var header = new DockPanel { LastChildFill = false, Margin = new Thickness(12, 4, 4, 0) };
            var copy = new Button { Content = "copy", ToolTip = "Copy the code", Focusable = false };
            if (TryFindResource("CodeCopy") is Style style) copy.Style = style;
            copy.Click += (_, e) =>
            {
                e.Handled = true;
                CopyCode(copy, code);
            };
            DockPanel.SetDock(copy, Dock.Right);
            header.Children.Add(copy);
            var label = CodeHighlighter.Label(block.Language);
            if (label.Length > 0) header.Children.Add(new TextBlock { Text = label, Foreground = muted, VerticalAlignment = VerticalAlignment.Center });

            var key = block.Language + "\n" + code;
            if (!_highlights.TryGetValue(key, out var tokens)) tokens = CodeHighlighter.Highlight(block.Language, code);
            highlights[key] = tokens;

            var pre = new Paragraph { Margin = new Thickness(0), Padding = new Thickness(12, 2, 12, 8) };
            foreach (var token in tokens)
            {
                AddLines(pre, token.Text, colors.TryGetValue(token.Kind, out var brush) ? brush : null);
            }

            var section = new Section { Background = background, Margin = new Thickness(0, 2, 0, 10) };
            section.Blocks.Add(new BlockUIContainer(header) { Margin = new Thickness(0) });
            section.Blocks.Add(pre);
            return section;
        }

        /// <summary>Puts the code on the clipboard with Windows line endings and says so on the button for a moment.</summary>
        void CopyCode(Button button, string code)
        {
            bool copied = TryCopy(code.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
            button.Content = copied ? "copied" : "copy failed";
            button.Foreground = Resource(copied ? "SuccessBrush" : "ErrorBrush", copied ? Brushes.LightGreen : Brushes.IndianRed);
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = CopiedFor };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                button.Content = "copy";
                button.ClearValue(ForegroundProperty);
            };
            timer.Start();
        }

        /// <summary>Puts <paramref name="text"/> on the clipboard (not through WPF's Clipboard: see <see cref="NativeMethods.CopyText"/>).</summary>
        bool TryCopy(string text)
        {
            var owner = PresentationSource.FromVisual(this) is HwndSource source ? source.Handle : IntPtr.Zero;
            return NativeMethods.CopyText(owner, text);
        }

        /// <summary>Adds <paramref name="text"/> as runs, with a line break for each '\n'.</summary>
        static void AddLines(Paragraph paragraph, string text, Brush? foreground = null)
        {
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) paragraph.Inlines.Add(new LineBreak());
                if (lines[i].Length == 0) continue;
                var run = new Run(lines[i]);
                if (foreground is not null) run.Foreground = foreground;
                paragraph.Inlines.Add(run);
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
