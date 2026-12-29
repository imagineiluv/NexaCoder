using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace NexaCoder.Tools.Word
{
    /// <summary>
    /// A Word document as lines of text: "# " before headings, a line for each table row, what a reader sees beside the text
    /// (comments, changes that are tracked, footnotes) in square brackets. Elements are told by their names without the
    /// namespace, which is another one in "strict" files.
    /// </summary>
    internal sealed class WordDocument
    {
        /// <summary>Longer paragraphs take several lines, so that no text is lost where long lines are cut.</summary>
        const int LineChars = 400;
        const int QuotedChars = 60;
        const long MaxPartChars = 200_000_000;

        static readonly Regex Part = new(@"^/?(?<name>word/(?:document\d*|styles|comments|commentsExtended|footnotes|endnotes|header\d*|footer\d*)\.xml)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex HeadingName = new(@"^heading (?<level>[1-9])$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        readonly Dictionary<string, XElement> _parts;
        readonly Dictionary<string, XElement> _styles = new(StringComparer.Ordinal);
        readonly List<string> _boxes = new();
        readonly Dictionary<string, StringBuilder> _commented = new(StringComparer.Ordinal);
        readonly List<string> _openComments = new();
        readonly List<string> _comments = new();
        readonly List<string> _notes = new();

        WordDocument(Dictionary<string, XElement> parts) => _parts = parts;

        public List<string> Lines { get; } = new();

        public List<(int Line, string Text)> Headings { get; } = new();

        public int Tables { get; private set; }

        public int Pictures { get; private set; }

        public int Comments { get; private set; }

        public int Changes { get; private set; }

        /// <summary>Who made the tracked changes.</summary>
        public SortedSet<string> Authors { get; } = new(StringComparer.CurrentCulture);

        public bool HasMergedCells { get; private set; }

        /// <summary>From Word's "flat" form: all parts of the package in one XML text.</summary>
        public static WordDocument FromFlat(string xml)
        {
            var parts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            using var reader = XmlReader.Create(new StringReader(xml), Settings());
            reader.MoveToContent();
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "part")
                {
                    reader.Read();
                    continue;
                }

                var match = Part.Match(reader.GetAttribute("name", reader.NamespaceURI) ?? "");
                if (match.Success) parts[match.Groups["name"].Value] = ((XElement)XNode.ReadFrom(reader)).Elements().First(e => e.Name.LocalName == "xmlData").Elements().First();
                else reader.Skip(); // pictures, above all
            }

            return Create(parts);
        }

        /// <summary>From a .docx file, without Word.</summary>
        public static WordDocument FromZip(Stream stream)
        {
            var parts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in zip.Entries)
            {
                var match = Part.Match(entry.FullName.Replace('\\', '/'));
                if (!match.Success) continue;
                using var content = entry.Open();
                using var reader = XmlReader.Create(content, Settings());
                parts[match.Groups["name"].Value] = XElement.Load(reader);
            }

            return Create(parts);
        }

        /// <summary>From text alone, as Word gives it: a paragraph ends with a return, a table cell with a bell.</summary>
        public static WordDocument FromText(string text)
        {
            var document = new WordDocument(new Dictionary<string, XElement>());
            foreach (var paragraph in text.Replace("\r\a", " | ").Replace("\a", " | ").Replace('\v', '\n').Split('\r')) document.Add(new string(paragraph.Where(c => c >= ' ' || c == '\n').ToArray()));
            document.TrimEnd();
            return document;
        }

        static XmlReaderSettings Settings() => new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * MaxPartChars, IgnoreComments = true, IgnoreProcessingInstructions = true };

        static WordDocument Create(Dictionary<string, XElement> parts)
        {
            var document = new WordDocument(parts);
            var main = parts.Where(p => p.Key.StartsWith("word/document", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value).FirstOrDefault();
            var body = main is null ? null : Child(main, "body");
            if (body is null) throw new InvalidDataException("There is no document in the file.");
            document.Read(body);
            return document;
        }

        void Read(XElement body)
        {
            if (_parts.TryGetValue("word/styles.xml", out var styles))
            {
                foreach (var style in styles.Elements().Where(e => e.Name.LocalName == "style")) if (Value(style, "styleId") is { } id) _styles[id] = style;
            }

            foreach (var kind in new[] { "header", "footer" })
            {
                var texts = _parts.Where(p => p.Key.StartsWith("word/" + kind, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(p => Flat(p.Value)).Where(t => t.Length > 0).Distinct();
                foreach (var text in texts) Add($"[{kind}] {text}");
            }

            if (Lines.Count > 0) Lines.Add("");
            Blocks(body.Elements());
            TrimEnd();
            Notes("footnotes", "footnote", "^");
            Notes("endnotes", "endnote", "^e");
            AddComments();
        }

        // ---- blocks ----

        void Blocks(IEnumerable<XElement> elements)
        {
            foreach (var e in elements)
            {
                switch (e.Name.LocalName)
                {
                    case "p":
                        Paragraph(e);
                        break;
                    case "tbl":
                        Table(e);
                        break;
                    case "sdt":
                        Blocks(Child(e, "sdtContent")?.Elements() ?? Enumerable.Empty<XElement>());
                        break;
                    case "ins":
                    case "del":
                    case "moveTo":
                    case "moveFrom":
                    case "customXml":
                    case "smartTag":
                        Blocks(e.Elements());
                        break;
                }
            }
        }

        void Paragraph(XElement p)
        {
            var text = Text(p);
            int level = text.Length == 0 ? 0 : Level(p);
            if (level > 0)
            {
                Headings.Add((Lines.Count + 1, text));
                text = new string('#', Math.Min(level, 6)) + " " + text;
            }

            Add(text);
            foreach (var box in _boxes) Add("[text box] " + box);
            _boxes.Clear();
        }

        void Add(string text)
        {
            foreach (var part in text.Split('\n'))
            {
                var line = part.Trim();
                if (line.Length == 0 && (Lines.Count == 0 || Lines[Lines.Count - 1].Length == 0)) continue;
                while (line.Length > LineChars)
                {
                    int at = line.LastIndexOf(' ', LineChars, LineChars / 2);
                    if (at <= 0) at = LineChars - (char.IsHighSurrogate(line[LineChars - 1]) ? 1 : 0);
                    Lines.Add(line.Substring(0, at).TrimEnd());
                    line = line.Substring(at).TrimStart();
                }

                Lines.Add(line);
            }
        }

        void TrimEnd()
        {
            while (Lines.Count > 0 && Lines[Lines.Count - 1].Length == 0) Lines.RemoveAt(Lines.Count - 1);
        }

        void Table(XElement table)
        {
            Tables++;
            if (Lines.Count > 0 && Lines[Lines.Count - 1].Length > 0) Lines.Add("");
            foreach (var row in Inside(table, "tr"))
            {
                Add("| " + string.Join(" | ", Cells(row)) + " |");
                foreach (var box in _boxes) Add("[text box] " + box);
                _boxes.Clear();
            }

            Lines.Add("");
        }

        IEnumerable<string> Cells(XElement row)
        {
            foreach (var cell in Inside(row, "tc"))
            {
                var properties = Child(cell, "tcPr");
                var merge = properties is null ? null : Child(properties, "vMerge");
                bool above = merge is not null && Value(merge, "val") != "restart";
                HasMergedCells |= above;
                yield return above ? "^" : Flat(cell).Replace("|", "\\|");
                int span = properties is not null && Child(properties, "gridSpan") is { } s && int.TryParse(Value(s, "val"), out int n) ? Math.Min(n, 63) : 1;
                for (int i = 1; i < span; i++)
                {
                    HasMergedCells = true;
                    yield return "<";
                }
            }
        }

        /// <summary>The rows of a table, or the cells of a row, also those that are wrapped in something.</summary>
        static IEnumerable<XElement> Inside(XElement parent, string name)
        {
            foreach (var e in parent.Elements())
            {
                if (e.Name.LocalName == name) yield return e;
                else if (e.Name.LocalName is "sdt" or "sdtContent" or "ins" or "del" or "customXml" or "smartTag")
                {
                    foreach (var inner in Inside(e, name)) yield return inner;
                }
            }
        }

        /// <summary>A cell, a note or a header on one line.</summary>
        string Flat(XElement container)
        {
            var parts = new List<string>();
            foreach (var e in container.Elements())
            {
                switch (e.Name.LocalName)
                {
                    case "p":
                        parts.Add(Text(e).Replace("\n", " / "));
                        break;
                    case "tbl":
                        parts.AddRange(Inside(e, "tr").Select(row => "(" + string.Join("; ", Inside(row, "tc").Select(Flat)) + ")"));
                        break;
                    case "sdt":
                    case "sdtContent":
                    case "ins":
                    case "del":
                    case "customXml":
                    case "smartTag":
                        parts.Add(Flat(e));
                        break;
                }
            }

            return string.Join(" / ", parts.Where(p => p.Length > 0));
        }

        // ---- text in a paragraph ----

        string Text(XElement paragraph)
        {
            var sb = new StringBuilder();
            Inline(paragraph, sb);
            var text = sb.ToString().Trim(' ', '\n');
            if (text.StartsWith("•", StringComparison.Ordinal)) text = "- " + text.Substring(1).TrimStart();
            else if (text.Length > 0 && Child(paragraph, "pPr") is { } properties && Child(properties, "numPr") is { } numbered && Child(numbered, "numId") is { } id && Value(id, "val") != "0") text = "- " + text;
            return text;
        }

        void Inline(XElement parent, StringBuilder sb)
        {
            foreach (var e in parent.Elements())
            {
                switch (e.Name.LocalName)
                {
                    case "r":
                        foreach (var part in e.Elements()) RunPart(part, sb);
                        break;
                    case "ins":
                    case "moveTo":
                        Change(e, sb, "[+", "+]");
                        break;
                    case "del":
                    case "moveFrom":
                        Change(e, sb, "[-", "-]");
                        break;
                    case "commentRangeStart":
                        if (Value(e, "id") is { } start)
                        {
                            _commented[start] = new StringBuilder();
                            _openComments.Add(start);
                        }

                        break;
                    case "commentRangeEnd":
                        _openComments.Remove(Value(e, "id") ?? "");
                        break;
                    case "sdt":
                        if (Child(e, "sdtContent") is { } content) Inline(content, sb);
                        break;
                    case "oMath":
                    case "oMathPara":
                        Append(sb, string.Concat(e.Descendants().Where(d => d.Name.LocalName == "t").Select(d => d.Value)));
                        break;
                    case "hyperlink":
                    case "fldSimple":
                    case "smartTag":
                    case "customXml":
                    case "dir":
                    case "bdo":
                        Inline(e, sb);
                        break;
                    case "AlternateContent":
                        RunPart(e, sb);
                        break;
                }
            }
        }

        void Change(XElement e, StringBuilder sb, string open, string close)
        {
            var inner = new StringBuilder();
            Inline(e, inner);
            if (inner.Length == 0) return;
            Changes++;
            if (Value(e, "author") is { Length: > 0 } author) Authors.Add(author);
            sb.Append(open).Append(inner).Append(close);
        }

        void RunPart(XElement e, StringBuilder sb)
        {
            switch (e.Name.LocalName)
            {
                case "t":
                case "delText":
                    Append(sb, Symbols(e.Value));
                    break;
                case "tab":
                case "ptab":
                    Append(sb, " ");
                    break;
                case "br" when Value(e, "type") is null or "textWrapping":
                case "cr":
                    Append(sb, "\n");
                    break;
                case "noBreakHyphen":
                    Append(sb, "-");
                    break;
                case "sym":
                    if (int.TryParse(Value(e, "char"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code)) Append(sb, Symbols(((char)(code < 0xF000 ? code + 0xF000 : code)).ToString()));
                    break;
                case "footnoteReference":
                    sb.Append("[^").Append(Value(e, "id")).Append(']');
                    break;
                case "endnoteReference":
                    sb.Append("[^e").Append(Value(e, "id")).Append(']');
                    break;
                case "commentReference":
                    if (Value(e, "id") is { } comment)
                    {
                        if (!_comments.Contains(comment)) _comments.Add(comment);
                        sb.Append("[comment ").Append(_comments.IndexOf(comment) + 1).Append(']');
                    }

                    break;
                case "ruby":
                    if (Child(e, "rubyBase") is { } ruby) Inline(ruby, sb);
                    break;
                case "AlternateContent":
                    // The same thing twice: for new programs and for old ones.
                    foreach (var part in (Child(e, "Choice") ?? Child(e, "Fallback"))?.Elements() ?? Enumerable.Empty<XElement>()) RunPart(part, sb);
                    break;
                case "drawing":
                case "pict":
                case "object":
                    Drawing(e, sb);
                    break;
            }
        }

        void Append(StringBuilder sb, string text)
        {
            sb.Append(text);
            foreach (var id in _openComments) _commented[id].Append(text);
        }

        /// <summary>Bullets and check marks are letters of a symbol font, which are nothing without it.</summary>
        static string Symbols(string text)
        {
            if (!text.Any(c => c >= '\uF000' && c <= '\uF0FF')) return text;
            return string.Concat(text.Select(c => c < '\uF000' || c > '\uF0FF' ? c : c switch
            {
                '\uF0FE' => '☑',
                '\uF0FD' => '☒',
                '\uF0A8' or '\uF06F' or '\uF071' => '☐',
                '\uF0FC' => '✓',
                '\uF0FB' => '✗',
                '\uF0E0' or '\uF0E8' => '→',
                _ => '•',
            }));
        }

        void Drawing(XElement e, StringBuilder sb)
        {
            var inside = e.Descendants().ToList();
            var boxes = inside.Where(d => d.Name.LocalName == "txbxContent" && !d.Ancestors().TakeWhile(a => a != e).Any(a => a.Name.LocalName is "txbxContent" or "Fallback")).ToList();
            foreach (var box in boxes)
            {
                var text = Flat(box);
                if (text.Length > 0) _boxes.Add(text);
            }

            var program = inside.FirstOrDefault(d => d.Name.LocalName == "OLEObject");
            if (program is not null) sb.Append("[object: ").Append(Value(program, "ProgID")).Append(']');
            else if (inside.Any(d => d.Name.LocalName == "chart")) sb.Append("[chart]");
            else if (inside.Any(d => d.Name.LocalName is "blip" or "imagedata"))
            {
                Pictures++;
                var named = inside.FirstOrDefault(d => d.Name.LocalName == "docPr");
                var description = (named is null ? null : Value(named, "descr") is { Length: > 0 } d1 ? d1 : Value(named, "title")) ?? "";
                description = string.Join(" ", description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                sb.Append(description.Length == 0 ? "[picture]" : $"[picture: {Cut(description, 2 * QuotedChars)}]");
            }
        }

        // ---- styles, notes, comments ----

        /// <summary>1 to 9 for a heading, by its style or what the style is based on; else 0.</summary>
        int Level(XElement paragraph)
        {
            if (Child(paragraph, "pPr") is not { } properties) return 0;
            if (Outline(properties) is int own) return own;
            var id = Child(properties, "pStyle") is { } used ? Value(used, "val") : null;
            for (int i = 0; i < 12 && id is not null && _styles.TryGetValue(id, out var style); i++)
            {
                if (Child(style, "pPr") is { } p && Outline(p) is int level) return level;
                var name = Child(style, "name") is { } n ? Value(n, "val") ?? "" : "";
                if (HeadingName.Match(name) is { Success: true } heading) return int.Parse(heading.Groups["level"].Value, CultureInfo.InvariantCulture);
                if (name.Equals("Title", StringComparison.OrdinalIgnoreCase)) return 1;
                id = Child(style, "basedOn") is { } b ? Value(b, "val") : null;
            }

            return 0;
        }

        /// <summary>The outline level that is set here: 0 for "body text", null when none is.</summary>
        static int? Outline(XElement properties) =>
            Child(properties, "outlineLvl") is { } o && int.TryParse(Value(o, "val"), out int level) ? (level >= 9 ? 0 : level + 1) : null;

        void Notes(string part, string name, string mark)
        {
            if (!_parts.TryGetValue($"word/{part}.xml", out var notes)) return;
            foreach (var note in notes.Elements().Where(e => e.Name.LocalName == name && Value(e, "type") is null or "normal"))
            {
                var text = Flat(note);
                if (text.Length > 0) _notes.Add($"[{mark}{Value(note, "id")}] {text}");
            }

            if (_notes.Count == 0) return;
            Lines.Add("");
            foreach (var note in _notes) Add(note);
            _notes.Clear();
        }

        void AddComments()
        {
            if (!_parts.TryGetValue("word/comments.xml", out var part)) return;
            var all = part.Elements().Where(e => e.Name.LocalName == "comment").ToList();
            foreach (var id in all.Select(c => Value(c, "id")).Where(id => id is not null && !_comments.Contains(id))) _comments.Add(id!);
            Comments = all.Count;
            if (all.Count == 0) return;

            // Answers and "resolved" are in a part of their own, which knows a comment by its last paragraph.
            string? Key(XElement comment) => comment.Elements().LastOrDefault(e => e.Name.LocalName == "p") is { } p ? Value(p, "paraId") : null;
            var more = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            if (_parts.TryGetValue("word/commentsExtended.xml", out var extended)) foreach (var e in extended.Elements()) if (Value(e, "paraId") is { } key) more[key] = e;
            var byKey = all.Where(c => Key(c) is not null).GroupBy(c => Key(c)!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => Value(g.First(), "id")!, StringComparer.OrdinalIgnoreCase);

            Lines.Add("");
            foreach (var comment in all.OrderBy(c => _comments.IndexOf(Value(c, "id") ?? "")))
            {
                var id = Value(comment, "id") ?? "";
                var sb = new StringBuilder($"[comment {_comments.IndexOf(id) + 1}] {Value(comment, "author")}");
                if (Value(comment, "date") is { Length: >= 10 } date) sb.Append(", ").Append(date.Substring(0, 10));
                var state = Key(comment) is { } key && more.TryGetValue(key, out var found) ? found : null;
                if (state is not null && Value(state, "paraIdParent") is { } parent && byKey.TryGetValue(parent, out var answered)) sb.Append($", answer to comment {_comments.IndexOf(answered) + 1}");
                else if (_commented.TryGetValue(id, out var quoted) && quoted.ToString().Trim() is { Length: > 0 } text) sb.Append(", on \"").Append(Cut(text.Replace("\n", " "), QuotedChars)).Append('"');
                if (state is not null && Value(state, "done") is "1" or "true") sb.Append(", resolved");
                Add(sb.Append(": ").Append(Flat(comment)).ToString());
            }
        }

        static string Cut(string text, int length) => text.Length <= length ? text : text.Substring(0, length).TrimEnd() + "...";

        static XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);

        static string? Value(XElement e, string name) => e.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;
    }
}
