using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NexaCoder.Desktop.Text
{
    public enum MdBlockKind
    {
        Paragraph,
        Heading,
        Code,
        ListItem,
        Quote,
        Rule,

        /// <summary>Lines starting with '|': a table (<see cref="MarkdownParser.ParseTable"/>), or as written when it is not one.</summary>
        Table,
    }

    public enum MdAlign
    {
        Left,
        Center,
        Right,
    }

    /// <summary>A table: the header, how each column is aligned, and the rows, each with a cell for every column.</summary>
    public sealed class MdTable
    {
        public MdTable(IReadOnlyList<string> header, IReadOnlyList<MdAlign> align, IReadOnlyList<IReadOnlyList<string>> rows)
        {
            Header = header;
            Align = align;
            Rows = rows;
        }

        public IReadOnlyList<string> Header { get; }
        public IReadOnlyList<MdAlign> Align { get; }
        public IReadOnlyList<IReadOnlyList<string>> Rows { get; }
    }

    public sealed class MdBlock
    {
        public MdBlock(MdBlockKind kind, string text, int level = 0, string marker = "", string language = "")
        {
            Kind = kind;
            Text = text;
            Level = level;
            Marker = marker;
            Language = language;
        }

        public MdBlockKind Kind { get; }

        /// <summary>The content; lines are separated by '\n'.</summary>
        public string Text { get; }

        /// <summary>Heading level (1-6) or list nesting (0 = top level).</summary>
        public int Level { get; }

        /// <summary>List marker as shown: "•" or "1.".</summary>
        public string Marker { get; }

        public string Language { get; }
    }

    public enum MdSpanKind
    {
        Text,
        Code,
        Bold,
        Italic,
    }

    public sealed class MdSpan
    {
        public MdSpan(MdSpanKind kind, string text)
        {
            Kind = kind;
            Text = text;
        }

        public MdSpanKind Kind { get; }
        public string Text { get; }
    }

    /// <summary>
    /// The markdown that models write: fenced code, headings, lists, quotes, rules, tables, and inline code, bold and italic.
    /// Lenient, so a reply can be shown while it streams in: an unclosed code fence takes the rest of the text.
    /// </summary>
    public static class MarkdownParser
    {
        // Closing #s need a space before them, so "## C#" keeps its '#'.
        static readonly Regex Heading = new(@"^(#{1,6})\s+(.*?)(?:\s+#+)?\s*$", RegexOptions.CultureInvariant);
        static readonly Regex ListItem = new(@"^(\s*)([-*+]|\d{1,3}[.)])\s+(.*)$", RegexOptions.CultureInvariant);
        static readonly Regex Rule = new(@"^\s{0,3}([-*_])(\s*\1){2,}\s*$", RegexOptions.CultureInvariant);
        static readonly Regex TableSeparator = new(@"^:?-+:?$", RegexOptions.CultureInvariant);
        static readonly Regex LineBreakTag = new(@"<br\s*/?>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public static IReadOnlyList<MdBlock> Parse(string? text)
        {
            var blocks = new List<MdBlock>();
            if (string.IsNullOrEmpty(text)) return blocks;

            var lines = text!.Replace("\r\n", "\n").Split('\n');
            var paragraph = new List<string>();

            void FlushParagraph()
            {
                if (paragraph.Count == 0) return;
                blocks.Add(new MdBlock(MdBlockKind.Paragraph, string.Join("\n", paragraph)));
                paragraph.Clear();
            }

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd();
                var trimmed = line.TrimStart();

                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                {
                    FlushParagraph();

                    // As in CommonMark: the fence is its run of ` or ~ (3 or more), and only a line of at least as many of the same
                    // character, with nothing after them, closes it. So ````markdown can hold a ```csharp block.
                    char fenceChar = trimmed[0];
                    int fenceLength = 0;
                    while (fenceLength < trimmed.Length && trimmed[fenceLength] == fenceChar) fenceLength++;
                    var language = trimmed.Substring(fenceLength).Trim();
                    var indent = lines[i].Length - lines[i].TrimStart().Length;
                    var code = new List<string>();
                    for (i++; i < lines.Length; i++)
                    {
                        if (ClosesFence(lines[i], fenceChar, fenceLength)) break;
                        code.Add(Unindent(lines[i].TrimEnd('\r'), indent));
                    }

                    blocks.Add(new MdBlock(MdBlockKind.Code, string.Join("\n", code), language: language));
                    continue;
                }

                if (trimmed.Length == 0)
                {
                    FlushParagraph();
                    continue;
                }

                if (trimmed.StartsWith('|'))
                {
                    FlushParagraph();
                    var table = new List<string> { trimmed };
                    while (i + 1 < lines.Length && lines[i + 1].TrimStart().StartsWith('|')) table.Add(lines[++i].Trim());
                    blocks.Add(new MdBlock(MdBlockKind.Table, string.Join("\n", table)));
                    continue;
                }

                var heading = Heading.Match(trimmed);
                if (heading.Success)
                {
                    FlushParagraph();
                    blocks.Add(new MdBlock(MdBlockKind.Heading, heading.Groups[2].Value, heading.Groups[1].Value.Length));
                    continue;
                }

                if (Rule.IsMatch(line))
                {
                    FlushParagraph();
                    blocks.Add(new MdBlock(MdBlockKind.Rule, ""));
                    continue;
                }

                var item = ListItem.Match(line);
                if (item.Success)
                {
                    FlushParagraph();
                    var marker = item.Groups[2].Value;
                    if (marker is "-" or "*" or "+") marker = "•";
                    blocks.Add(new MdBlock(MdBlockKind.ListItem, item.Groups[3].Value, item.Groups[1].Value.Replace("\t", "    ").Length / 2, marker));
                    continue;
                }

                if (trimmed.StartsWith('>'))
                {
                    FlushParagraph();
                    var quote = new List<string> { trimmed.Substring(1).TrimStart() };
                    while (i + 1 < lines.Length && lines[i + 1].TrimStart().StartsWith('>')) quote.Add(lines[++i].TrimStart().Substring(1).TrimStart());
                    blocks.Add(new MdBlock(MdBlockKind.Quote, string.Join("\n", quote)));
                    continue;
                }

                // A line that continues a list item belongs to it.
                if (paragraph.Count == 0 && blocks.Count > 0 && blocks[blocks.Count - 1].Kind == MdBlockKind.ListItem && line.StartsWith("  ", StringComparison.Ordinal))
                {
                    var last = blocks[blocks.Count - 1];
                    blocks[blocks.Count - 1] = new MdBlock(MdBlockKind.ListItem, last.Text + "\n" + trimmed, last.Level, last.Marker);
                    continue;
                }

                paragraph.Add(trimmed);
            }

            FlushParagraph();
            return blocks;
        }

        /// <summary>
        /// The rows of a table block. Null until its second line is a separator such as |---|:--:|, so a table that is still
        /// streaming in, or lines that only start with '|', show as written. A cell's &lt;br&gt; is a line break, and \| a '|'.
        /// </summary>
        public static MdTable? ParseTable(string text)
        {
            var lines = text.Split('\n');
            if (lines.Length < 2) return null;
            var separator = SplitRow(lines[1]);
            if (separator.Count == 0 || !separator.All(c => TableSeparator.IsMatch(c))) return null;

            var rows = lines.Skip(2).Select(SplitRow).Where(row => row.Any(cell => !string.IsNullOrWhiteSpace(cell))).ToList();
            var header = SplitRow(lines[0]);
            int columns = Math.Max(header.Count, rows.Select(r => r.Count).DefaultIfEmpty(0).Max());
            IReadOnlyList<string> Pad(List<string> cells)
            {
                while (cells.Count < columns) cells.Add("");
                return cells.Select(c => LineBreakTag.Replace(c, "\n")).ToList();
            }

            var align = separator.Select(c => c.Length > 1 && c[0] == ':' && c[c.Length - 1] == ':' ? MdAlign.Center
                : c[c.Length - 1] == ':' ? MdAlign.Right : MdAlign.Left).ToList();
            while (align.Count < columns) align.Add(MdAlign.Left);
            return new MdTable(Pad(header), align, rows.Select(Pad).ToList());
        }

        /// <summary>The cells of one table line; a '|' inside `code` or after a backslash is part of the cell.</summary>
        static List<string> SplitRow(string line)
        {
            var cells = new List<string>();
            var cell = new StringBuilder();
            var t = line.Trim();
            int start = t.StartsWith("|", StringComparison.Ordinal) ? 1 : 0;
            bool code = false;
            for (int i = start; i < t.Length; i++)
            {
                char c = t[i];
                if (c == '\\' && i + 1 < t.Length && t[i + 1] == '|')
                {
                    cell.Append('|');
                    i++;
                    continue;
                }

                if (c == '`') code = !code;
                if (c == '|' && !code)
                {
                    cells.Add(cell.ToString().Trim());
                    cell.Clear();
                    continue;
                }

                cell.Append(c);
            }

            // Text after the last '|' is a cell too (a row with no closing '|', or one still streaming in).
            if (cell.ToString().Trim().Length > 0) cells.Add(cell.ToString().Trim());
            return cells;
        }

        /// <summary>Splits text into plain, `code`, **bold** and *italic* runs. Unclosed markers stay as written.</summary>
        public static IReadOnlyList<MdSpan> ParseInline(string text)
        {
            var spans = new List<MdSpan>();
            var plain = new StringBuilder();

            void Add(MdSpanKind kind, string value)
            {
                if (plain.Length > 0)
                {
                    spans.Add(new MdSpan(MdSpanKind.Text, plain.ToString()));
                    plain.Clear();
                }

                if (value.Length > 0) spans.Add(new MdSpan(kind, value));
            }

            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '`')
                {
                    int ticks = 1;
                    while (i + ticks < text.Length && text[i + ticks] == '`') ticks++;
                    var fence = new string('`', ticks);
                    int close = text.IndexOf(fence, i + ticks, StringComparison.Ordinal);
                    if (close > i)
                    {
                        Add(MdSpanKind.Code, text.Substring(i + ticks, close - i - ticks).Trim());
                        i = close + ticks;
                        continue;
                    }
                }
                else if ((c == '*' || c == '_') && i + 1 < text.Length && text[i + 1] == c)
                {
                    var marker = new string(c, 2);
                    int close = text.IndexOf(marker, i + 2, StringComparison.Ordinal);

                    // With _: a name such as __init__ or __name__ (models often leave out the backticks), or __ inside a word, is not bold.
                    bool name = c == '_' && close > i + 2 &&
                        ((i > 0 && char.IsLetterOrDigit(text[i - 1])) ||
                         (close + 2 < text.Length && char.IsLetterOrDigit(text[close + 2])) ||
                         text.Substring(i + 2, close - i - 2).All(ch => char.IsLetterOrDigit(ch) || ch == '_'));
                    if (close > i + 2 && !char.IsWhiteSpace(text[i + 2]) && !name)
                    {
                        Add(MdSpanKind.Bold, text.Substring(i + 2, close - i - 2));
                        i = close + 2;
                        continue;
                    }

                    if (name)
                    {
                        // Kept as typed, underscores and all (else the single _ rule would make it italic).
                        plain.Append(text, i, close + 2 - i);
                        i = close + 2;
                        continue;
                    }
                }
                else if ((c == '*' || c == '_') && IsItalicStart(text, i))
                {
                    int close = text.IndexOf(c, i + 1);
                    // _ inside words (snake_case) is not emphasis.
                    if (close > i + 1 && !char.IsWhiteSpace(text[close - 1]) && (c == '*' || close + 1 >= text.Length || !char.IsLetterOrDigit(text[close + 1])))
                    {
                        Add(MdSpanKind.Italic, text.Substring(i + 1, close - i - 1));
                        i = close + 1;
                        continue;
                    }
                }

                plain.Append(c);
                i++;
            }

            Add(MdSpanKind.Text, "");
            return spans;
        }

        static bool IsItalicStart(string text, int i) =>
            i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]) && (i == 0 || !char.IsLetterOrDigit(text[i - 1]));

        static bool ClosesFence(string line, char fenceChar, int fenceLength)
        {
            var trimmed = line.Trim();
            if (trimmed.Length < fenceLength) return false;
            foreach (var ch in trimmed)
            {
                if (ch != fenceChar) return false;
            }

            return true;
        }

        static string Unindent(string line, int indent)
        {
            int n = 0;
            while (n < indent && n < line.Length && line[n] == ' ') n++;
            return line.Substring(n);
        }
    }
}
