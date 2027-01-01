using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace NexaCoder.Tools.Excel
{
    internal static class PdfSignalTable
    {
        internal static IEnumerable<Dictionary<string,string>> Extract(string name,Stream input,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var pdf = PdfDocument.Open(input,new ParsingOptions { UseLenientParsing = false });
            if (pdf.NumberOfPages is <1 or >64) throw new InvalidDataException(name+" • expected 1–64 pages.");
            var columns = SignalTable.Header.Split(' ');
            for (int p=1;p<=pdf.NumberOfPages;p++)
            {
                token.ThrowIfCancellationRequested();
                var page = pdf.GetPage(p);
                string where = name+" • p."+p;
                int line = 0;
                foreach (var text in PageLines(page,where))
                {
                    token.ThrowIfCancellationRequested();
                    line++;
                    var values = text.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
                    string location = $"p.{p} • row {line}";
                    if (line == 1 && values.SequenceEqual(columns)) continue;
                    if (line == 1 || values.Length != columns.Length || text.Length > 512)
                        throw new InvalidDataException(name+" • "+location+" • review the table. Expected "+SignalTable.Header);
                    var row = new Dictionary<string,string> { ["source"]=name,["location"]=location,["raw"]=text };
                    for (int i=0;i<columns.Length;i++) row.Add(columns[i],values[i]);
                    yield return row;
                }
                if (line < 2) throw new InvalidDataException(where+" • no data rows.");
            }
        }

        internal static IEnumerable<string> PageLines(Page page,string where)
        {
            var letters = page.Letters;
            if (letters.Count > 20000) throw new InvalidDataException(where+" • too many characters.");
            if (letters.All(l => string.IsNullOrWhiteSpace(l.Value)))
                throw new InvalidDataException(where+(page.NumberOfImages > 0
                    ? " • image-only page. Review the scan and supply verified text."
                    : " • no readable text. Review this page."));
            if (letters.Any(l => l.TextOrientation != TextOrientation.Horizontal ||
                (int)l.RenderingMode > 2 || l.Value.Contains('\uFFFD') || l.Value.Any(char.IsControl)))
                throw new InvalidDataException(where+" • review rotated, hidden or undecodable text.");
            return Lines(letters);
        }

        // PDF text operations can arrive in column order. Regroup by baseline before reading left to right.
        static IEnumerable<string> Lines(IReadOnlyList<Letter> letters)
        {
            var ordered = letters.OrderByDescending(l => l.StartBaseLine.Y).ToArray();
            for (int i=0;i<ordered.Length;)
            {
                var start = i++;
                double y = ordered[start].StartBaseLine.Y;
                while (i < ordered.Length && y - ordered[i].StartBaseLine.Y <= 1.25) i++;
                var text = new StringBuilder();
                Letter? previous = null;
                foreach (var letter in ordered.Skip(start).Take(i-start).OrderBy(l => l.StartBaseLine.X))
                {
                    if (previous != null && letter.StartBaseLine.X - previous.EndBaseLine.X >
                        Math.Max(1,Math.Min(letter.PointSize,previous.PointSize)*0.22)) text.Append(' ');
                    text.Append(letter.Value);
                    previous = letter;
                }
                if (!string.IsNullOrWhiteSpace(text.ToString())) yield return text.ToString().Trim();
            }
        }
    }
}
