using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UglyToad.PdfPig.Content;

namespace NexaCoder.Tools.Excel
{
    internal static class PdfTextLayout
    {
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
