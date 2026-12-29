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

    /// <summary>A place to open in the editor: a file (repository path with '/', or a full path) and a line (0: no particular line).</summary>
    public sealed class FileLocation
    {
        public FileLocation(string path, int line = 0)
        {
            Path = path;
            Line = Math.Max(0, line);
        }

        public string Path { get; }
        public int Line { get; }

        public string Tooltip => "Open " + this + " in the editor (/editor chooses which)";

        public override string ToString() => Line > 0 ? Path + ":" + Line.ToString(CultureInfo.InvariantCulture) : Path;

        /// <summary>The place of the first added or removed row: where an edit starts.</summary>
        public static FileLocation? FirstChange(IEnumerable<DiffLine> rows)
        {
            foreach (var row in rows)
            {
                if (row.Kind is DiffLineKind.Added or DiffLineKind.Removed && row.Location is not null) return row.Location;
            }

            return null;
        }
    }

    /// <summary>One row of a diff view: the line without its +/- sign, with its old and new line numbers.</summary>
    public sealed class DiffLine
    {
        public DiffLine(DiffLineKind kind, string text, int? oldNumber, int? newNumber, FileLocation? location = null)
        {
            Kind = kind;
            Text = text;
            OldNumber = oldNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
            NewNumber = newNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
            Location = location;
        }

        public DiffLineKind Kind { get; }
        public string Text { get; }
        public string OldNumber { get; }
        public string NewNumber { get; }

        /// <summary>Where the row is in the file as it is now (a removed line: where it was); null for notes, or when the file is not known.</summary>
        public FileLocation? Location { get; }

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

        /// <summary>
        /// The rows of <paramref name="diff"/>. With <paramref name="file"/> (as the view shows it: repository path or full path),
        /// each row also gets the line to open in the editor.
        /// </summary>
        public static IReadOnlyList<DiffLine> Parse(string? diff, string? file = null)
        {
            var rows = new List<DiffLine>();
            if (string.IsNullOrEmpty(diff)) return rows;
            if (string.IsNullOrWhiteSpace(file)) file = null;

            // The rows of a database have no line numbers, and no line to open.
            bool numbered = true;
            FileLocation? At(int line) => file is null || !numbered ? null : new FileLocation(file, Math.Max(1, line));
            int? Number(int line) => numbered ? line : null;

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
                    rows.Add(new DiffLine(DiffLineKind.Hunk, line, null, null, At(newNumber)));
                }
                else if (line.StartsWith("@@ ", StringComparison.Ordinal))
                {
                    inHunk = true;
                    numbered = false;
                    rows.Add(new DiffLine(DiffLineKind.Hunk, line.Trim('@', ' '), null, null));
                }
                else if (line.StartsWith('+'))
                {
                    rows.Add(new DiffLine(DiffLineKind.Added, line.Substring(1), null, Number(newNumber), At(newNumber)));
                    newNumber++;
                }
                else if (line.StartsWith('-') && inHunk)
                {
                    // Gone from the file: open where it was, at the line that follows it now.
                    rows.Add(new DiffLine(DiffLineKind.Removed, line.Substring(1), Number(oldNumber++), null, At(newNumber)));
                }
                else if (line.StartsWith(' ') && inHunk)
                {
                    rows.Add(new DiffLine(DiffLineKind.Context, line.Substring(1), oldNumber++, newNumber, At(newNumber)));
                    newNumber++;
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
