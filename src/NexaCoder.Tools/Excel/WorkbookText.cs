using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.Excel
{
    /// <summary>Shows a sheet of a workbook as the read tool shows a text file: one line for each row, with Excel's row numbers.</summary>
    internal static class WorkbookText
    {
        const long MaxFileBytes = 50_000_000;
        const int MaxColumns = 60;
        const int MaxFormulas = 20;
        const int MaxMerged = 10;
        const int MaxSheets = 50;
        const int LastRow = 1_048_576;
        const int LastColumn = 16_384;

        /// <summary>A column that is read alone may have longer texts than a table.</summary>
        const int AloneMaxChars = 8_000;

        const string Advice = "Ask the user to save it as .xlsx without a password, or the sheet as .csv.";

        static readonly Regex Range = new(@"^\$?(?<c1>[A-Za-z]{1,3})?\$?(?<r1>\d{1,7})?(?:(?<to>:)\$?(?<c2>[A-Za-z]{1,3})?\$?(?<r2>\d{1,7})?)?$", RegexOptions.CultureInvariant);
        static readonly Regex Reference = new(@"(?<![A-Za-z0-9_.""])(\$?)([A-Z]{1,3})(\$?)(\d{1,7})(?![A-Za-z0-9_(])", RegexOptions.CultureInvariant);

        sealed class Area
        {
            public int FirstRow = 1;
            public int LastRow = WorkbookText.LastRow;
            public int FirstColumn = 1;
            public int LastColumn = WorkbookText.LastColumn;

            public bool IsOneColumn => FirstColumn == LastColumn;
        }

        /// <param name="where">A sheet, a range or both, as in a formula: "Orders", "Orders!C5:H40", "C5:H40".</param>
        /// <param name="room">About how many characters one read may give the model.</param>
        public static ToolResult Read(string full, string display, string? where, int? offset, int? limit, ToolLimits limits, CancellationToken cancellationToken, string? view = null, bool includeImages = false, int room = 12_000)
        {
            if (new FileInfo(full).Length > MaxFileBytes) return ToolResult.Error($"{display} is too large. Ask the user to save the sheet you need as .csv.");
            try
            {
                if (Path.GetFileName(full).StartsWith("~$", StringComparison.Ordinal)) return ToolResult.Error($"{display} is not a workbook but the file Excel keeps next to an open one. Read the workbook without \"~$\" in its name.");

                // It may be open in Excel, which keeps the file for writing.
                using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!Workbook.IsReadable(full) || IsCompound(stream)) return ToolResult.Error($"{display} is in an Excel format that cannot be read, or has a password. {Advice}");
                if (stream.Length == 0) return ToolResult.Error($"{display} is empty (0 bytes). Ask the user whether it was saved, or is still being copied or synced.");
                if (!IsZip(stream)) return ToolResult.Error($"{display} is no Excel workbook, whatever its name says: such a file is a ZIP package, and this one does not begin like one. It may be text (.csv) or a web page saved as .xlsx. {Advice}");
                using var book = Workbook.Open(stream);
                return Read(book, display, where, offset, limit, limits, cancellationToken, view, includeImages, room);
            }
            catch (Exception ex) when (ex is InvalidDataException or XmlException)
            {
                return ToolResult.Error($"{display} cannot be read as an Excel workbook; it is damaged or not whole (still being copied or synced?): {ex.Message} {Advice}");
            }
        }

        /// <summary>Text in a file of this name would only damage it.</summary>
        public static string CannotWrite(string display) => $"{display} is an Excel workbook, which the file tools cannot write. Write a .csv, or code that makes or changes the workbook.";

        static ToolResult Read(Workbook book, string display, string? where, int? offset, int? limit, ToolLimits limits, CancellationToken cancellationToken, string? view, bool includeImages, int room)
        {
            if (book.Sheets.Count == 0) return ToolResult.Error($"{display} has no sheets.");
            var (sheet, area) = Find(book, (where ?? "").Trim());
            if (sheet is null) return ToolResult.Error($"{display} has no sheet or range '{where}'. {List(book, null)}");
            var sheets = List(book, sheet);
            if (!sheet.HasCells) return ToolResult.Error($"Sheet {Quoted(sheet)} of {display} has a chart and no cells. {sheets}".TrimEnd());

            bool diagramOnly = string.Equals(view, "diagram", StringComparison.OrdinalIgnoreCase);
            bool wholeSheet = area.FirstRow == 1 && area.LastRow == LastRow && area.FirstColumn == 1 && area.LastColumn == LastColumn && offset is null && limit is null;
            if (diagramOnly && !wholeSheet) return ToolResult.Error("Diagram evidence covers an entire worksheet; select the whole sheet (no row range, offset or limit).");
            var pictures = includeImages && wholeSheet ? new List<WorkbookPicture>() : null;
            var drawing = wholeSheet ? WorkbookDrawing.Read(book, sheet, Math.Max(1000, diagramOnly ? room : room / 3), cancellationToken, pictures, display) : "";
            ToolResult WithPictures(string text) => ToolResult.Ok(text) with { WorkbookPictures = pictures is { Count: > 0 } ? pictures : null };
            var header = $"{display} sheet {Quoted(sheet)}\n" + (sheets.Length > 0 ? sheets + "\n" : "");
            if (diagramOnly) return WithPictures(header + (drawing.Length > 0 ? drawing : "No drawing objects found."));
            var table = ReadTable(book, sheet, area, display, sheets, offset, limit, limits, cancellationToken);
            if (drawing.Length == 0) return table;
            if (table.IsError) return table;
            if (table.Output.StartsWith(display + " is empty.", StringComparison.Ordinal)) return WithPictures(header + drawing);
            return WithPictures(header + drawing + "\n\nCell data:\n" + table.Output);
        }

        static ToolResult ReadTable(Workbook book, Workbook.Sheet sheet, Area area, string display, string sheets, int? offset, int? limit, ToolLimits limits, CancellationToken cancellationToken)
        {
            int start = Math.Max(area.FirstRow, offset ?? 1);
            int maxRows = Math.Max(1, limits.ReadMaxLines);
            if (limit is int l && l > 0) maxRows = Math.Min(maxRows, l);
            var content = book.Read(sheet, start, area.LastRow, area.FirstColumn, area.LastColumn, maxRows, cancellationToken);
            if (content.LastRow == 0) return ToolResult.Ok($"{display} is empty.\nThat is its sheet {Quoted(sheet)}. {sheets}".TrimEnd());
            if (start > content.LastRow) return ToolResult.Error($"Row {start} is past the end of sheet {Quoted(sheet)} ({content.LastRow} rows).");
            if (content.Cells.Count == 0) return ToolResult.Ok($"{display} (rows {start}-{content.EndRow} of {content.LastRow}) sheet {Quoted(sheet)}\nThese cells are empty.");

            // Columns with nothing in them only cost room.
            var columns = content.Cells.Select(c => c.Column).Distinct().OrderBy(c => c).ToList();
            int? nextColumn = columns.Count > MaxColumns ? columns[MaxColumns] : null;
            columns = columns.Take(MaxColumns).ToList();
            int maxChars = area.IsOneColumn ? AloneMaxChars : limits.LineMaxChars;
            string? cut = null;

            var body = new StringBuilder("     | ").Append(string.Join(" | ", columns.Select(Workbook.ColumnName))).Append('\n');
            int end = content.EndRow;
            int previous = 0;
            foreach (var row in content.Cells.GroupBy(c => c.Row))
            {
                var texts = new string[columns.Count];
                foreach (var cell in row)
                {
                    int at = columns.BinarySearch(cell.Column);
                    if (at < 0) continue;
                    var text = Line(cell.Text ?? "=" + cell.Formula);
                    if (text.Length > maxChars)
                    {
                        text = text.Substring(0, maxChars) + "...";
                        cut ??= Workbook.ColumnName(cell.Column) + cell.Row;
                    }

                    texts[at] = text;
                }

                var line = $"{row.Key,5}| {string.Join(" | ", texts, 0, Array.FindLastIndex(texts, t => t is not null) + 1)}\n";
                if (body.Length + line.Length > limits.ReadMaxBytes && previous > 0)
                {
                    end = previous;
                    break;
                }

                body.Append(line);
                previous = row.Key;
            }

            var sb = new StringBuilder($"{display} (rows {start}-{end} of {content.LastRow}) sheet {Quoted(sheet)}\n");
            if (sheets.Length > 0) sb.Append(sheets).Append('\n');
            sb.Append(body);
            if (end < Math.Min(content.LastRow, area.LastRow)) sb.Append($"... more rows. Continue with offset={end + 1}.\n");
            if (nextColumn is int next) sb.Append($"... more columns. Read them with sheet=\"{sheet.Name}!{Workbook.ColumnName(next)}:{Workbook.ColumnName(LastColumn)}\".\n");
            if (cut is not null && !area.IsOneColumn) sb.Append($"Long texts are cut (\"...\"). Read one in full with sheet=\"{sheet.Name}!{cut}\".\n");
            sb.Append(Formulas(content.Cells.Where(c => c.Row <= end && (nextColumn is null || c.Column < nextColumn))));
            sb.Append(Merged(content.Merged, start, end));
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        static (Workbook.Sheet? Sheet, Area Area) Find(Workbook book, string where)
        {
            var first = book.Sheets.FirstOrDefault(s => s.HasCells && !s.Hidden) ?? book.Sheets[0];
            if (where.Length == 0) return (first, new Area());
            Workbook.Sheet? Named(string name) => book.Sheets.FirstOrDefault(s => s.Name == name) ?? book.Sheets.FirstOrDefault(s => s.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

            if ((Named(where) ?? Named(where.Trim('\'', '"'))) is { } whole) return (whole, new Area());
            if (int.TryParse(where, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= book.Sheets.Count) return (book.Sheets[number - 1], new Area());
            int mark = where.LastIndexOf('!');

            // Without a sheet "Sum" is a wrong name and not the column SUM.
            if (mark < 0 && where.IndexOf(':') < 0 && !where.Any(char.IsDigit)) return (null, new Area());
            var sheet = mark < 0 ? first : Named(where.Substring(0, mark).Trim().Trim('\'').Replace("''", "'"));
            var area = AreaOf(where.Substring(mark + 1).Trim());
            return sheet is null || area is null ? (null, new Area()) : (sheet, area);
        }

        /// <summary>"C5:H40", "C:H", "5:40" or "C5".</summary>
        static Area? AreaOf(string range)
        {
            var m = Range.Match(range);
            if (!m.Success || range.Length == 0) return null;
            bool one = !m.Groups["to"].Success;
            int Row(string group, int none) => m.Groups[group].Success ? int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture) : none;
            int Column(string group, int none) => m.Groups[group].Success ? Workbook.Column(m.Groups[group].Value) : none;
            int r1 = Row("r1", 1), r2 = Row(one ? "r1" : "r2", LastRow), c1 = Column("c1", 1), c2 = Column(one ? "c1" : "c2", LastColumn);
            return new Area { FirstRow = Math.Max(1, Math.Min(r1, r2)), LastRow = Math.Max(r1, r2), FirstColumn = Math.Min(c1, c2), LastColumn = Math.Max(c1, c2) };
        }

        /// <summary>The sheets, or the others when one is shown; empty when there are none.</summary>
        static string List(Workbook book, Workbook.Sheet? shown)
        {
            var others = book.Sheets.Where(s => s != shown).ToList();
            if (others.Count == 0) return "";
            return (shown is null ? "Sheets: " : "Other sheets: ") + string.Join(", ", others.Take(MaxSheets).Select(s => Quoted(s) + (s.Hidden ? " (hidden)" : "") + (s.HasCells ? "" : " (chart)"))) +
                   (others.Count > MaxSheets ? $" and {others.Count - MaxSheets} more" : "") + ". Read one with the sheet argument.";
        }

        static string Quoted(Workbook.Sheet sheet) => "\"" + sheet.Name + "\"";

        /// <summary>A cell's text on one line; "|" separates the cells.</summary>
        static string Line(string text) => text.Trim().Replace("\r\n", "\n").Replace("\r", "\n").Replace("|", "\\|").Replace("\n", "\\n");

        /// <summary>Each formula once, with the cells it was copied to: "D2:D300 =B2*C2".</summary>
        static string Formulas(IEnumerable<Workbook.Cell> cells)
        {
            var groups = cells.Where(c => c.Formula is not null).GroupBy(c => Relative(c.Formula!, c.FormulaAt.Row, c.FormulaAt.Column)).ToList();
            if (groups.Count == 0) return "";
            var lines = groups.Take(MaxFormulas).Select(g =>
            {
                int top = g.Min(c => c.Row), bottom = g.Max(c => c.Row), left = g.Min(c => c.Column), right = g.Max(c => c.Column), count = g.Count();
                var first = Workbook.ColumnName(left) + top;
                var at = count == 1 ? first : first + ":" + Workbook.ColumnName(right) + bottom;
                if (count != (bottom - top + 1) * (right - left + 1)) at += $" ({count} cells)";
                var one = g.First();
                var home = Workbook.ColumnName(one.FormulaAt.Column) + one.FormulaAt.Row;
                var formula = Line(one.Formula!);
                if (formula.Length > 300) formula = formula.Substring(0, 300) + "...";
                return $"\n{at} ={formula}" + (home == first ? "" : $" (as in {home})");
            });
            return "Formulas (the cells above show the saved results):" + string.Concat(lines) + (groups.Count > MaxFormulas ? $"\n... {groups.Count - MaxFormulas} more" : "") + "\n";
        }

        /// <summary>The formula with its references counted from its own cell, so that copies of it are the same.</summary>
        static string Relative(string formula, int row, int column) => Reference.Replace(formula, m =>
        {
            int c = Workbook.Column(m.Groups[2].Value), r = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            return (m.Groups[3].Length > 0 ? $"R{r}" : $"R[{r - row}]") + (m.Groups[1].Length > 0 ? $"C{c}" : $"C[{c - column}]");
        });

        static string Merged(List<string> ranges, int start, int end)
        {
            var shown = ranges.Where(r => AreaOf(r) is { } area && area.FirstRow <= end && area.LastRow >= start).ToList();
            return shown.Count == 0 ? "" : "Merged cells (the value is in the first one): " + string.Join(", ", shown.Take(MaxMerged)) + (shown.Count > MaxMerged ? $" and {shown.Count - MaxMerged} more" : "") + "\n";
        }

        /// <summary>The container of the old formats, and of a workbook with a password.</summary>
        static bool IsZip(Stream stream)
        {
            bool found = stream.ReadByte() == 'P' && stream.ReadByte() == 'K';
            stream.Position = 0;
            return found;
        }

        static bool IsCompound(Stream stream)
        {
            bool found = stream.ReadByte() == 0xD0 && stream.ReadByte() == 0xCF;
            stream.Position = 0;
            return found;
        }
    }
}
