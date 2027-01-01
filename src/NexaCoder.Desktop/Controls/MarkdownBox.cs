using System;
using System.Collections.Generic;
using System.Globalization;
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

        /// <summary>
        /// What is shown, block by block. An answer that streams in changes at its end, so only the blocks from the first difference on are
        /// made again: a new document for each piece of a long answer kept the window from taking keys for a second and more.
        /// </summary>
        readonly List<ShownBlock> _shown = new();

        sealed class ShownBlock
        {
            public ShownBlock(MdBlock source, Block? made)
            {
                Source = source;
                Made = made;
                Margin = made?.Margin ?? default;
            }

            public MdBlock Source { get; }

            /// <summary>Null for a table without any text.</summary>
            public Block? Made { get; }

            /// <summary>The last block has no space under it, until another one follows.</summary>
            public Thickness Margin { get; }

            public bool Shows(MdBlock block) =>
                Source.Kind == block.Kind && Source.Level == block.Level && Source.Marker == block.Marker && Source.Language == block.Language && Source.Text == block.Text;
        }

        public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
            nameof(Markdown), typeof(string), typeof(MarkdownBox), new PropertyMetadata("", (d, _) => ((MarkdownBox)d)._pace.Request()));

        readonly RenderPace _pace;

        public MarkdownBox()
        {
            IsReadOnly = true;
            IsReadOnlyCaretVisible = false;
            IsUndoEnabled = false; // or each piece of an answer is kept to be undone

            // The copy buttons of code blocks are part of the document; without this they would be disabled.
            IsDocumentEnabled = true;
            BorderThickness = new Thickness(0);
            Background = Brushes.Transparent;
            Padding = new Thickness(0);
            FocusVisualStyle = null;
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Document = new FlowDocument { PagePadding = new Thickness(0) };
            _pace = new RenderPace(Dispatcher, Render);
            SizeChanged += (_, e) =>
            {
                if (e.WidthChanged) FitTables();
            };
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

        Brush Resource(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == ForegroundProperty && IsLoaded)
            {
                Replace(0, MarkdownParser.Parse(Markdown));
                FitTables();
            }
        }

        internal void Render()
        {
            var blocks = MarkdownParser.Parse(Markdown);
            int same = 0;
            while (same < _shown.Count && same < blocks.Count && _shown[same].Shows(blocks[same])) same++;
            if (same < _shown.Count || same < blocks.Count) Replace(same, blocks);
            FitTables();
        }

        /// <summary>Shows <paramref name="blocks"/>, of which the first <paramref name="same"/> are shown already.</summary>
        void Replace(int same, IReadOnlyList<MdBlock> blocks)
        {
            var doc = Document;
            doc.FontFamily = FontFamily;
            doc.FontSize = FontSize;
            doc.Foreground = Resource("TextBrush", Brushes.Gainsboro);
            doc.TextAlignment = TextAlignment.Left;

            var brushes = new BlockBrushes(this);
            using (DeclareChangeBlock())
            {
                if (same == 0) doc.Blocks.Clear();
                foreach (var old in _shown.Skip(same).Reverse())
                {
                    if (same > 0 && old.Made is not null) doc.Blocks.Remove(old.Made);
                }

                int kept = _shown.Take(same).Count(s => s.Made is not null);
                _shown.RemoveRange(same, _shown.Count - same);
                foreach (var block in blocks.Skip(same))
                {
                    var shown = new ShownBlock(block, Make(block, brushes));
                    if (shown.Made is not null) doc.Blocks.Add(shown.Made);
                    _shown.Add(shown);
                }

                // No space under the last block, so the answer lines up with what follows.
                var made = _shown.Where(s => s.Made is not null).ToList();
                for (int i = Math.Max(0, kept - 1); i < made.Count; i++)
                {
                    var margin = made[i].Margin;
                    made[i].Made!.Margin = i == made.Count - 1 ? new Thickness(margin.Left, margin.Top, margin.Right, 0) : margin;
                }
            }
        }

        sealed class BlockBrushes
        {
            public BlockBrushes(MarkdownBox box)
            {
                Muted = box.Resource("MutedBrush", Brushes.Gray);
                Element = box.Resource("ElementBrush", Brushes.DimGray);
                Heading = box.Resource("AccentBrush", Brushes.MediumPurple);
                Code = box.Resource("SuccessBrush", Brushes.LightGreen);
                Marker = box.Resource("PrimaryBrush", Brushes.SandyBrown);
                Border = box.Resource("BorderBrush", Brushes.Gray);
                Colors = box.CodeColors();
            }

            public Brush Muted { get; }
            public Brush Element { get; }
            public Brush Heading { get; }
            public Brush Code { get; }
            public Brush Marker { get; }
            public Brush Border { get; }
            public Dictionary<CodeTokenKind, Brush> Colors { get; }
        }

        Block? Make(MdBlock block, BlockBrushes brushes)
        {
            switch (block.Kind)
            {
                case MdBlockKind.Heading:
                    var h = new Paragraph { Margin = new Thickness(0, 6, 0, 6), FontWeight = FontWeights.Bold, Foreground = brushes.Heading };
                    AddInlines(h, block.Text, brushes.Element, brushes.Code);
                    return h;
                case MdBlockKind.Code:
                    return CodeBlock(block, brushes.Element, brushes.Muted, brushes.Colors);
                case MdBlockKind.Table when MarkdownParser.ParseTable(block.Text) is { } rows:
                    return TableBlock(rows, brushes.Border, brushes.Element, brushes.Code);
                case MdBlockKind.Table:
                    var table = new Paragraph
                    {
                        Margin = new Thickness(0, 2, 0, 10),
                        Padding = new Thickness(12, 8, 12, 8),
                        BorderBrush = brushes.Border,
                        BorderThickness = new Thickness(1, 0, 0, 0),
                    };
                    AddLines(table, block.Text);
                    return table;
                case MdBlockKind.ListItem:
                    var li = new Paragraph { Margin = new Thickness(16 * block.Level, 0, 0, 3), TextIndent = 0 };
                    li.Inlines.Add(new Run(block.Marker + " ") { Foreground = brushes.Marker });
                    AddInlines(li, block.Text, brushes.Element, brushes.Code);
                    return li;
                case MdBlockKind.Quote:
                    var quote = new Paragraph
                    {
                        Margin = new Thickness(0, 0, 0, 8),
                        Padding = new Thickness(10, 0, 0, 0),
                        BorderBrush = brushes.Border,
                        BorderThickness = new Thickness(2, 0, 0, 0),
                        Foreground = brushes.Muted,
                    };
                    AddInlines(quote, block.Text, brushes.Element, brushes.Code);
                    return quote;
                case MdBlockKind.Rule:
                    return new Paragraph { Margin = new Thickness(0, 4, 0, 10), BorderBrush = brushes.Border, BorderThickness = new Thickness(0, 0, 0, 1), FontSize = 2 };
                default:
                    var p = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                    AddInlines(p, block.Text, brushes.Element, brushes.Code);
                    return p;
            }
        }

        /// <summary>
        /// A table with lines between its cells and the header on the code background, as wide as its text needs (see FitTables).
        /// Columns without any text are left out; null when none is left.
        /// </summary>
        Block? TableBlock(MdTable rows, Brush border, Brush headerBackground, Brush code)
        {
            var columns = Enumerable.Range(0, rows.Header.Count).Where(c => rows.Header[c].Length > 0 || rows.Rows.Any(r => r[c].Length > 0)).ToList();
            if (columns.Count == 0) return null;
            var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 2, 0, 10), BorderBrush = border, BorderThickness = new Thickness(1, 1, 0, 0) };
            foreach (int c in columns) table.Columns.Add(new TableColumn());
            var widths = new double[columns.Count];
            table.Tag = widths;

            var group = new TableRowGroup();
            TableRow Row(IReadOnlyList<string> cells, bool header)
            {
                var row = new TableRow();
                if (header) row.Background = headerBackground;
                for (int i = 0; i < columns.Count; i++)
                {
                    int c = columns[i];
                    var p = new Paragraph
                    {
                        Margin = new Thickness(0),
                        TextAlignment = rows.Align[c] switch { MdAlign.Center => TextAlignment.Center, MdAlign.Right => TextAlignment.Right, _ => TextAlignment.Left },
                    };
                    if (header) p.FontWeight = FontWeights.Bold;
                    AddInlines(p, cells[c], headerBackground, code);
                    widths[i] = Math.Max(widths[i], WidthOf(p, (cells[c], header)));
                    row.Cells.Add(new TableCell(p) { Padding = new Thickness(CellPadding, 2, CellPadding, 2), BorderBrush = border, BorderThickness = new Thickness(0, 0, 1, 1) });
                }

                return row;
            }

            group.Rows.Add(Row(rows.Header, header: true));
            foreach (var r in rows.Rows) group.Rows.Add(Row(r, header: false));
            table.RowGroups.Add(group);
            return table;
        }

        const double CellPadding = 8;

        readonly Dictionary<(string Text, bool Header), double> _widths = new(); // an answer is drawn again with every piece that arrives

        /// <summary>How wide a cell is when nothing in it wraps.</summary>
        double WidthOf(Paragraph cell, (string Text, bool Header) key)
        {
            if (_widths.TryGetValue(key, out var known)) return known;
            double widest = 0, line = 0;
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var mode = TextOptions.GetTextFormattingMode(this); // "Display" gives every letter whole pixels
            Walk(cell.Inlines, key.Header ? FontWeights.Bold : FontWeight);
            return _widths[key] = Math.Ceiling(Math.Max(widest, line)) + 2 * CellPadding + 3;

            void Walk(InlineCollection inlines, FontWeight outer)
            {
                foreach (var inline in inlines)
                {
                    var weight = inline is Bold ? FontWeights.Bold : outer;
                    if (inline is Span span)
                    {
                        Walk(span.Inlines, weight);
                    }
                    else if (inline is LineBreak)
                    {
                        widest = Math.Max(widest, line);
                        line = 0;
                    }
                    else if (inline is Run run)
                    {
                        var face = new Typeface(FontFamily, FontStyle, weight, FontStretch);
                        line += new FormattedText(run.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, FontSize, Brushes.Black, null, mode, dpi).WidthIncludingTrailingWhitespace;
                    }
                }
            }
        }

        /// <summary>
        /// A table takes the width its text needs, not all there is: three short columns across a wide window are hard to read. When it does
        /// not fit, the short columns keep their width and the long ones share the rest.
        /// </summary>
        void FitTables()
        {
            if (ActualWidth <= 0) return;
            foreach (var table in Document.Blocks.OfType<Table>())
            {
                if (table.Tag is not double[] widths) continue;
                double room = ActualWidth - 2, whole = widths.Sum();
                bool fits = whole <= room;
                table.Margin = new Thickness(0, 2, fits ? Math.Floor(room - whole) : 0, 10);
                var isLong = widths.Select(_ => !fits).ToArray();
                for (bool changed = !fits; changed;)
                {
                    changed = false;
                    double share = (room - widths.Where((_, i) => !isLong[i]).Sum()) / Math.Max(1, isLong.Count(l => l));
                    for (int i = 0; i < widths.Length; i++)
                    {
                        if (!isLong[i] || widths[i] > share) continue;
                        isLong[i] = false;
                        changed = true;
                    }
                }

                for (int i = 0; i < widths.Length; i++)
                {
                    table.Columns[i].Width = isLong[i] ? new GridLength(Math.Min(widths[i], room), GridUnitType.Star) : new GridLength(widths[i]);
                }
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
        Block CodeBlock(MdBlock block, Brush background, Brush muted, Dictionary<CodeTokenKind, Brush> colors)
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

            var pre = new Paragraph { Margin = new Thickness(0), Padding = new Thickness(12, 2, 12, 8) };
            foreach (var token in CodeHighlighter.Highlight(block.Language, code))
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
