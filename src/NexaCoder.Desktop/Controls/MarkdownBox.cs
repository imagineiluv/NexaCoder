using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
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
            SizeChanged += (_, e) => { if (e.WidthChanged) FitTables(); };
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
                    case MdBlockKind.Table when MarkdownParser.ParseTable(block.Text) is { } rows:
                        if (rows.Rows.Count > 0 || rows.Header.Any(h => !string.IsNullOrWhiteSpace(h)))
                            doc.Blocks.Add(TableBlock(rows, border, element, code));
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
            FitTables();
            _highlights = highlights;
        }

        /// <summary>
        /// Size columns to their content and omit empty columns in the rendered table.
        /// </summary>
        Block TableBlock(MdTable rows, Brush border, Brush headerBackground, Brush code)
        {
            var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 2, 0, 10), BorderBrush = border, BorderThickness = new Thickness(1, 1, 0, 0) };
            var columns = Enumerable.Range(0, rows.Header.Count)
                .Where(c => !string.IsNullOrWhiteSpace(rows.Header[c]) || rows.Rows.Any(row => !string.IsNullOrWhiteSpace(row[c])))
                .ToList();
            double width = 0;
            foreach (int c in columns)
            {
                // Reserve one em per character for CJK text. Let WPF wrap long cells in narrow windows.
                int longest = rows.Rows.Select(r => r[c]).Prepend(rows.Header[c]).Max(t => t.Split('\n').Max(line => line.Length));
                width += 12 + Math.Max(2, longest) * FontSize;
                table.Columns.Add(new TableColumn { Width = GridLength.Auto });
            }
            table.Tag = width;

            var group = new TableRowGroup();
            TableRow Row(IReadOnlyList<string> cells, bool header)
            {
                var row = new TableRow();
                if (header) row.Background = headerBackground;
                foreach (int c in columns)
                {
                    var p = new Paragraph
                    {
                        Margin = new Thickness(0),
                        TextAlignment = rows.Align[c] switch { MdAlign.Center => TextAlignment.Center, MdAlign.Right => TextAlignment.Right, _ => TextAlignment.Left },
                    };
                    if (header) p.FontWeight = FontWeights.Bold;
                    AddInlines(p, cells[c], headerBackground, code);
                    row.Cells.Add(new TableCell(p) { Padding = new Thickness(5, 1, 5, 1), BorderBrush = border, BorderThickness = new Thickness(0, 0, 1, 1) });
                }

                return row;
            }

            group.Rows.Add(Row(rows.Header, header: true));
            foreach (var r in rows.Rows) group.Rows.Add(Row(r, header: false));
            table.RowGroups.Add(group);
            return table;
        }

        void FitTables()
        {
            foreach (var table in Document.Blocks.OfType<Table>())
            {
                if (table.Tag is double width)
                    table.Margin = new Thickness(0, 2, Math.Max(0, ActualWidth - width - 12), 10);
            }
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
            bool copied = TextCopy.Copy(this, code);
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
                paragraph.Inlines.AddRange(Inlines(lines[i], codeBackground, codeForeground));
            }
        }

        /// <summary>The runs of one line; bold and italic text can hold code, as in **`Completed`**.</summary>
        static IEnumerable<Inline> Inlines(string text, Brush codeBackground, Brush codeForeground)
        {
            foreach (var span in MarkdownParser.ParseInline(text))
            {
                switch (span.Kind)
                {
                    case MdSpanKind.Code:
                        yield return new Run(span.Text) { Background = codeBackground, Foreground = codeForeground };
                        break;
                    case MdSpanKind.Bold:
                    case MdSpanKind.Italic:
                        Span styled = span.Kind == MdSpanKind.Bold ? new Bold() : new Italic();
                        styled.Inlines.AddRange(Inlines(span.Text, codeBackground, codeForeground));
                        yield return styled;
                        break;
                    default:
                        yield return new Run(span.Text);
                        break;
                }
            }
        }
    }
}
