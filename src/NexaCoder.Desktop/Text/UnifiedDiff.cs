using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NexaCoder.Desktop.Text
{
    public enum DiffLineKind
    {
        Hunk,
        Context,
        Added,
        Removed,

        /// <summary>A line that is not part of the file: "new file A.cs (12 lines)", "... (diff truncated)".</summary>
        Note,
    }

    /// <summary>One row of a diff view: the line without its +/- sign, with its old and new line numbers.</summary>
    public sealed class DiffLine
    {
        public DiffLine(DiffLineKind kind, string text, int? oldNumber, int? newNumber)
        {
            Kind = kind;
            Text = text;
            OldNumber = oldNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
            NewNumber = newNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
        }

        public DiffLineKind Kind { get; }
        public string Text { get; }
        public string OldNumber { get; }
        public string NewNumber { get; }

        public string Sign => Kind switch
        {
            DiffLineKind.Added => "+",
            DiffLineKind.Removed => "-",
            _ => "",
        };
    }

    /// <summary>Reads the unified diffs that LineDiff writes (and the "new file" previews of the write tool) into rows.</summary>
    public static class UnifiedDiff
    {
        static readonly Regex HunkHeader = new(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@", RegexOptions.CultureInvariant);

        public static IReadOnlyList<DiffLine> Parse(string? diff)
        {
            var rows = new List<DiffLine>();
            if (string.IsNullOrEmpty(diff)) return rows;

            int oldNumber = 1, newNumber = 1;
            bool inHunk = false;
            foreach (var raw in diff!.TrimEnd('\n').Split('\n'))
            {
                var line = raw.TrimEnd('\r');

                // The file names: the view shows them in its title. Inside a hunk the same text is a changed line.
                if (!inHunk && (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal))) continue;

                var hunk = HunkHeader.Match(line);
                if (hunk.Success)
                {
                    inHunk = true;
                    oldNumber = int.Parse(hunk.Groups[1].Value, CultureInfo.InvariantCulture);
                    newNumber = int.Parse(hunk.Groups[2].Value, CultureInfo.InvariantCulture);
                    rows.Add(new DiffLine(DiffLineKind.Hunk, line, null, null));
                }
                else if (line.StartsWith('+'))
                {
                    rows.Add(new DiffLine(DiffLineKind.Added, line.Substring(1), null, newNumber++));
                }
                else if (line.StartsWith('-') && inHunk)
                {
                    rows.Add(new DiffLine(DiffLineKind.Removed, line.Substring(1), oldNumber++, null));
                }
                else if (line.StartsWith(' ') && inHunk)
                {
                    rows.Add(new DiffLine(DiffLineKind.Context, line.Substring(1), oldNumber++, newNumber++));
                }
                else if (line.Length > 0)
                {
                    rows.Add(new DiffLine(DiffLineKind.Note, line, null, null));
                }
            }

            return rows;
        }
    }
}
