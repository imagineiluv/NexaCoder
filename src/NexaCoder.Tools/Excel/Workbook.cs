using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;

namespace NexaCoder.Tools.Excel
{
    /// <summary>
    /// Reads the cells of an Excel workbook (.xlsx, a zip of XML files) without Excel or a package. Only the rows that are asked
    /// for are kept, and only the texts these rows use.
    /// </summary>
    internal sealed class Workbook : IDisposable
    {
        internal sealed class Sheet
        {
            public string Name = "";
            public string Part = "";
            public bool Hidden;

            /// <summary>False for a chart or dialog on a sheet of its own.</summary>
            public bool HasCells = true;
        }

        internal sealed class Cell
        {
            public int Row;
            public int Column;

            /// <summary>What is shown; null when only a formula is stored, as programs other than Excel write it.</summary>
            public string? Text;

            /// <summary>Without the "="; for a cell that shares another cell's formula, that cell's.</summary>
            public string? Formula;

            /// <summary>The cell <see cref="Formula"/> is written for.</summary>
            public (int Row, int Column) FormulaAt;

            internal string Type = "";
            internal string Raw = "";
            internal bool HasValue;
            internal int Style;
            internal string? Shared;
        }

        internal sealed class Content
        {
            public List<Cell> Cells { get; } = new();

            /// <summary>The number of the last row with something in it.</summary>
            public int LastRow { get; set; }

            /// <summary>The last row that was looked at in full; less than asked for when there were too many cells.</summary>
            public int EndRow { get; set; }

            public List<string> Merged { get; } = new();
        }

        enum Format
        {
            General,
            Date,
            Elapsed,
            Percent,
        }

        /// <summary>Characters of XML in one part. A small file can unpack to gigabytes.</summary>
        const long MaxPartChars = 150_000_000;

        const int MaxCells = 20_000;

        static readonly HashSet<string> Readable = new(StringComparer.OrdinalIgnoreCase) { ".xlsx", ".xlsm", ".xltx", ".xltm" };
        static readonly HashSet<string> Other = new(StringComparer.OrdinalIgnoreCase) { ".xls", ".xlsb", ".xlt" };
        static readonly Regex Escaped = new("_x([0-9A-Fa-f]{4})_", RegexOptions.CultureInvariant);

        // Texts, padding, colours and locales in a number format; not [h], [m] and [s].
        static readonly Regex NotInFormat = new(@"""[^""]*""|\\.|[_*].|\[(?!h+\]|m+\]|s+\])[^\]]*\]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex DateParts = new("[ymdhs]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        readonly ZipArchive _zip;
        readonly HashSet<string> _duplicateParts = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, ZipArchiveEntry> _parts = new(StringComparer.OrdinalIgnoreCase);
        readonly string? _stringsPart;
        readonly string? _stylesPart;
        readonly bool _from1904;
        List<Format>? _formats;

        Workbook(ZipArchive zip)
        {
            _zip = zip;
            foreach (var entry in zip.Entries)
            {
                string part = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (_parts.ContainsKey(part)) _duplicateParts.Add(part);
                _parts[part] = entry;
            }

            var book = Relations("").FirstOrDefault(r => r.Type == "officeDocument").Target ?? "xl/workbook.xml";
            var relations = Relations(book);
            _stringsPart = relations.FirstOrDefault(r => r.Type == "sharedStrings").Target;
            _stylesPart = relations.FirstOrDefault(r => r.Type == "styles").Target;

            using var reader = OpenPart(book) ?? throw new InvalidDataException("It has no workbook part.");
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "workbookPr") _from1904 = reader.GetAttribute("date1904") is "1" or "true";
                if (reader.LocalName != "sheet") continue;
                var id = RelationId(reader);
                var relation = relations.FirstOrDefault(r => r.Id == id);
                Sheets.Add(new Sheet
                {
                    Name = reader.GetAttribute("name") ?? "",
                    Hidden = reader.GetAttribute("state") is "hidden" or "veryHidden",
                    Part = relation.Target ?? "",
                    HasCells = relation.Type == "worksheet",
                });
            }
        }

        public List<Sheet> Sheets { get; } = new();

        /// <summary>Whether the file name is that of an Excel workbook, of any version.</summary>
        public static bool IsWorkbook(string path) => IsReadable(path) || Other.Contains(Path.GetExtension(path));

        public static bool IsReadable(string path) => Readable.Contains(Path.GetExtension(path));

        /// <exception cref="InvalidDataException">It is not a workbook, or a damaged one.</exception>
        public static Workbook Open(Stream stream)
        {
            var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            try
            {
                return new Workbook(zip);
            }
            catch
            {
                zip.Dispose();
                throw;
            }
        }

        public void Dispose() => _zip.Dispose();

        /// <summary>The cells of rows <paramref name="first"/> to <paramref name="last"/>, at most <paramref name="maxRows"/> rows that have any.</summary>
        public Content Read(Sheet sheet, int first, int last, int firstColumn, int lastColumn, int maxRows, CancellationToken cancellationToken)
        {
            var content = new Content { EndRow = last };
            var shared = new Dictionary<string, Cell>(StringComparer.Ordinal);
            using (var reader = OpenPart(sheet.Part) ?? throw new InvalidDataException($"The part of sheet \"{sheet.Name}\" is missing."))
            {
                ReadCells(reader, content, shared, first, last, firstColumn, lastColumn, maxRows, cancellationToken);
            }

            foreach (var cell in content.Cells.Where(c => c.Formula is null && c.Shared is not null))
            {
                if (!shared.TryGetValue(cell.Shared!, out var master)) continue;
                cell.Formula = master.Formula;
                cell.FormulaAt = master.FormulaAt;
            }

            var strings = Strings(new HashSet<int>(content.Cells.Where(c => c.HasValue && c.Type == "s").Select(c => Number(c.Raw))), cancellationToken);
            foreach (var cell in content.Cells) cell.Text = cell.HasValue ? Show(cell, strings) : null;
            return content;
        }

        /// <param name="shared">Gets the cells other cells take their formula from, by its number.</param>
        static void ReadCells(XmlReader reader, Content content, Dictionary<string, Cell> shared, int first, int last, int firstColumn, int lastColumn, int maxRows, CancellationToken cancellationToken)
        {
            int row = 0, column = 0, rows = 0, lastKept = 0;
            bool full = false, phonetic = false;
            Cell? cell = null;
            StringBuilder? into = null;
            var value = new StringBuilder();
            var formula = new StringBuilder();
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        into = null;
                        switch (reader.LocalName)
                        {
                            case "row":
                                cancellationToken.ThrowIfCancellationRequested();
                                int r = Number(reader.GetAttribute("r"));
                                row = r > 0 ? r : row + 1;
                                column = 0;
                                break;
                            case "c":
                                int c = Column(reader.GetAttribute("r"));
                                column = c > 0 ? c : column + 1;
                                value.Clear();
                                formula.Clear();
                                cell = reader.IsEmptyElement ? null : new Cell { Row = row, Column = column, Type = reader.GetAttribute("t") ?? "n", Style = Number(reader.GetAttribute("s")) };
                                break;
                            case "v" when cell is not null:
                            case "t" when cell is not null && !phonetic:
                                cell.HasValue = true;
                                if (!reader.IsEmptyElement) into = value;
                                break;
                            case "rPh":
                                phonetic = !reader.IsEmptyElement;
                                break;
                            case "f" when cell is not null:
                                if (reader.GetAttribute("t") == "shared") cell.Shared = reader.GetAttribute("si") ?? "";
                                if (!reader.IsEmptyElement) into = formula;
                                break;
                            case "mergeCell" when content.Merged.Count < 1000:
                                if (reader.GetAttribute("ref") is { Length: > 0 } range) content.Merged.Add(range);
                                break;
                        }

                        break;

                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                    case XmlNodeType.Whitespace:
                    case XmlNodeType.SignificantWhitespace:
                        into?.Append(reader.Value);
                        break;

                    case XmlNodeType.EndElement:
                        into = null;
                        if (reader.LocalName == "rPh") phonetic = false;
                        if (reader.LocalName != "c" || cell is null) break;
                        var done = cell;
                        cell = null;
                        done.Raw = value.ToString();
                        if (done.Raw.Length == 0) done.HasValue = false;
                        if (formula.Length > 0)
                        {
                            done.Formula = formula.ToString();
                            done.FormulaAt = (done.Row, done.Column);
                            if (done.Shared is not null) shared[done.Shared] = done;
                        }

                        if (!done.HasValue && done.Formula is null && done.Shared is null) break; // only a border or a colour
                        content.LastRow = Math.Max(content.LastRow, row);
                        if (full || row < first || row > last || column < firstColumn || column > lastColumn) break;
                        if (row != lastKept)
                        {
                            if (rows == maxRows || content.Cells.Count >= MaxCells)
                            {
                                full = true;
                                content.EndRow = lastKept;
                                break;
                            }

                            rows++;
                            lastKept = row;
                        }

                        content.Cells.Add(done);
                        break;
                }
            }

            content.EndRow = Math.Min(content.EndRow, content.LastRow);
        }

        /// <summary>The shared texts with these numbers.</summary>
        Dictionary<int, string> Strings(HashSet<int> wanted, CancellationToken cancellationToken)
        {
            var result = new Dictionary<int, string>();
            if (wanted.Count == 0 || _stringsPart is null) return result;
            using var reader = OpenPart(_stringsPart);
            if (reader is null) return result;
            int index = -1, max = wanted.Max();
            bool phonetic = false, reading = false;
            var text = new StringBuilder();
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        reading = false;
                        if (reader.LocalName == "si")
                        {
                            if (++index > max) return result;
                            if (index % 1000 == 0) cancellationToken.ThrowIfCancellationRequested();
                            text.Clear();
                        }
                        else if (reader.LocalName == "rPh")
                        {
                            phonetic = !reader.IsEmptyElement; // how a Japanese text is read aloud
                        }
                        else if (reader.LocalName == "t")
                        {
                            reading = !phonetic && !reader.IsEmptyElement && wanted.Contains(index);
                        }

                        break;

                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                    case XmlNodeType.Whitespace:
                    case XmlNodeType.SignificantWhitespace:
                        if (reading) text.Append(reader.Value);
                        break;

                    case XmlNodeType.EndElement:
                        reading = false;
                        if (reader.LocalName == "rPh") phonetic = false;
                        if (reader.LocalName == "si" && wanted.Contains(index)) result[index] = text.ToString();
                        break;
                }
            }

            return result;
        }

        string Show(Cell cell, Dictionary<int, string> strings)
        {
            switch (cell.Type)
            {
                case "s":
                    return Unescape(strings.TryGetValue(Number(cell.Raw), out var text) ? text : "");
                case "str":
                case "inlineStr":
                    return Unescape(cell.Raw);
                case "b":
                    return cell.Raw.Trim() == "1" ? "TRUE" : "FALSE";
                case "n":
                    break;
                default:
                    return cell.Raw; // an error ("#N/A") or an ISO date
            }

            if (!double.TryParse(cell.Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return cell.Raw;
            switch (FormatOf(cell.Style))
            {
                case Format.Date when Date(number) is { } date:
                    return date;
                case Format.Elapsed when Math.Abs(number) < 1_000_000:
                    long seconds = (long)Math.Round(Math.Abs(number) * 86400);
                    return $"{(number < 0 ? "-" : "")}{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}";
                case Format.Percent:
                    return Plain(number * 100) + "%";
                default:
                    return cell.Raw.All(char.IsDigit) ? cell.Raw : Plain(number);
            }
        }

        /// <summary>Without the digits Excel does not show either: 0.30000000000000004 is 0.3.</summary>
        static string Plain(double number)
        {
            double size = Math.Abs(number);
            if (size == 0) return "0";
            return size > 1e-12 && size < 1e27 ? ((decimal)number).ToString(CultureInfo.InvariantCulture) : number.ToString("G15", CultureInfo.InvariantCulture);
        }

        string? Date(double number)
        {
            if (number < 0 || number > 2_950_000) return null;
            if (_from1904 && number >= 1) number += 1462;

            // Excel counts a 29 February 1900 that never was.
            else if (number >= 1 && number < 60) number++;
            var time = new DateTime(1899, 12, 30).AddSeconds(Math.Round(number * 86400));
            var clock = time.ToString(time.Second == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);
            if (number < 1) return clock;
            var day = time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return time.TimeOfDay == TimeSpan.Zero ? day : day + " " + clock;
        }

        Format FormatOf(int style)
        {
            _formats ??= ReadFormats();
            return style >= 0 && style < _formats.Count ? _formats[style] : Format.General;
        }

        List<Format> ReadFormats()
        {
            var result = new List<Format>();
            if (_stylesPart is null) return result;
            using var reader = OpenPart(_stylesPart);
            if (reader is null) return result;
            var own = new Dictionary<int, Format>();
            string list = "";
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == list) list = "";
                if (reader.NodeType != XmlNodeType.Element) continue;
                switch (reader.LocalName)
                {
                    case "numFmts":
                    case "cellXfs":
                        list = reader.IsEmptyElement ? "" : reader.LocalName;
                        break;
                    case "numFmt" when list == "numFmts":
                        own[Number(reader.GetAttribute("numFmtId"))] = Kind(reader.GetAttribute("formatCode") ?? "");
                        break;
                    case "xf" when list == "cellXfs":
                        int id = Number(reader.GetAttribute("numFmtId"));
                        result.Add(own.TryGetValue(id, out var format) ? format : BuiltIn(id));
                        break;
                }
            }

            return result;
        }

        /// <summary>The formats every workbook has; 27 to 36 and 50 to 58 are dates in the East Asian versions of Excel.</summary>
        static Format BuiltIn(int id) => id switch
        {
            9 or 10 => Format.Percent,
            (>= 14 and <= 22) or (>= 27 and <= 36) or 45 or 47 or (>= 50 and <= 58) => Format.Date,
            46 => Format.Elapsed,
            _ => Format.General,
        };

        static Format Kind(string code)
        {
            var rest = NotInFormat.Replace(code, "").Split(';')[0];
            if (rest.IndexOf('[') >= 0) return Format.Elapsed;
            if (rest.IndexOf("General", StringComparison.OrdinalIgnoreCase) >= 0) return Format.General;
            return DateParts.IsMatch(rest) ? Format.Date : rest.IndexOf('%') >= 0 ? Format.Percent : Format.General;
        }

        internal XmlReader? OpenPart(string part, long maxChars = MaxPartChars)
        {
            if (_duplicateParts.Contains(part)) throw new InvalidDataException("Duplicate workbook part.");
            if (!_parts.TryGetValue(part, out var entry)) return null;
            return XmlReader.Create(entry.Open(), new XmlReaderSettings
            {
                CloseInput = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = maxChars,
            });
        }

        internal byte[]? ReadPartBytes(string part, int maxBytes, CancellationToken token)
        {
            if (_duplicateParts.Contains(part) || !_parts.TryGetValue(part,out var entry) || entry.Length <= 0 || entry.Length > maxBytes) return null;
            using var input = entry.Open();
            using var output = new MemoryStream((int)entry.Length);
            var buffer = new byte[8192];
            int n;
            while ((n=input.Read(buffer,0,buffer.Length))>0)
            {
                token.ThrowIfCancellationRequested();
                if (output.Length+n>maxBytes) return null;
                output.Write(buffer,0,n);
            }
            return output.Length==entry.Length ? output.ToArray() : null;
        }

        /// <summary>What a part refers to, with the last word of each type ("worksheet") and full part names.</summary>
        internal List<(string Id, string Type, string? Target)> Relations(string part, bool includeExternal = false)
        {
            int slash = part.LastIndexOf('/');
            var folder = part.Substring(0, slash + 1);
            var result = new List<(string, string, string?)>();
            using var reader = OpenPart(folder + "_rels/" + part.Substring(slash + 1) + ".rels");
            while (reader is not null && reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship") continue;
                bool external = reader.GetAttribute("TargetMode") == "External";
                if (external && !includeExternal) continue;
                var type = reader.GetAttribute("Type") ?? "";
                result.Add((reader.GetAttribute("Id") ?? "", type.Substring(type.LastIndexOf('/') + 1), external ? null : Resolve(folder, reader.GetAttribute("Target") ?? "")));
            }

            return result;
        }

        static string Resolve(string folder, string target)
        {
            if (target.StartsWith("/", StringComparison.Ordinal)) return target.TrimStart('/');
            var names = new List<string>();
            foreach (var name in (folder + target).Split('/'))
            {
                if (name == "..")
                {
                    if (names.Count > 0) names.RemoveAt(names.Count - 1);
                }
                else if (name.Length > 0 && name != ".")
                {
                    names.Add(name);
                }
            }

            return string.Join("/", names);
        }

        /// <summary>The r:id attribute; its namespace differs between the two variants of the format.</summary>
        internal static string RelationId(XmlReader reader)
        {
            string id = "";
            while (reader.MoveToNextAttribute())
            {
                if (reader.LocalName == "id" && reader.NamespaceURI.Length > 0) id = reader.Value;
            }

            reader.MoveToElement();
            return id;
        }

        /// <summary>"_x000D_" is how a character that XML does not allow is written.</summary>
        static string Unescape(string text) =>
            text.IndexOf("_x", StringComparison.Ordinal) < 0 ? text : Escaped.Replace(text, m => ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

        static int Number(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

        /// <summary>The column of "AB12": 28. 0 when there is none.</summary>
        internal static int Column(string? reference)
        {
            int column = 0;
            foreach (char c in reference ?? "")
            {
                if (c == '$') continue;
                int letter = char.ToUpperInvariant(c) - 'A';
                if (letter < 0 || letter > 25 || column > 20_000) break;
                column = column * 26 + letter + 1;
            }

            return column;
        }

        /// <summary>"AB" for 28.</summary>
        internal static string ColumnName(int column)
        {
            var name = "";
            for (; column > 0; column = (column - 1) / 26) name = (char)('A' + (column - 1) % 26) + name;
            return name;
        }
    }
}
