using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A small model that has to move or remove code sometimes puts // before the lines instead. It builds and the tests pass, and
    /// the model finds nothing wrong when it looks at its own diff. This finds the lines.
    /// </summary>
    public static class LeftInComments
    {
        /// <summary>One line can be a remark that happens to repeat the code.</summary>
        const int MinLines = 2;

        static readonly Regex AsksForComments = new(@"주석|\bcomment", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>What to tell the model when lines of code of a changed file are comments now, or null.</summary>
        public static string? Found(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            if (AsksForComments.IsMatch(request)) return null;
            foreach (var file in files.Where(f => f.Exists && f.Original is not null && f.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    if (!File.Exists(file.Original)) continue;
                    var lines = Lines(TextFile.Read(file.Original!).Text, TextFile.Read(file.Target).Text);
                    if (lines.Count < MinLines) continue;
                    return $"{display(file.Target)} still has {lines.Count} lines of the code it had before, as comments (lines {lines[0]}-{lines[lines.Count - 1]}). " +
                           "Code that is not needed there any more is deleted, not put in comments: delete those comment lines.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // only a hint
                }
            }

            return null;
        }

        /// <summary>The numbers of the comment lines that were code before the change.</summary>
        internal static IReadOnlyList<int> Lines(string before, string after)
        {
            var code = new Dictionary<string, int>(StringComparer.Ordinal);
            var comments = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in TextFile.SplitLines(before))
            {
                if (Commented(line) is { } text) comments.Add(text);
                else if (IsCode(line.Trim())) code[line.Trim()] = code.TryGetValue(line.Trim(), out var n) ? n + 1 : 1;
            }

            // A line that is still there as code was not turned into a comment.
            var now = TextFile.SplitLines(after);
            foreach (var line in now.Select(l => l.Trim()))
            {
                if (code.TryGetValue(line, out var n)) code[line] = n - 1;
            }

            var found = new List<int>();
            for (int i = 0; i < now.Count; i++)
            {
                if (Commented(now[i]) is not { } text || comments.Contains(text) || !code.TryGetValue(text, out var left) || left <= 0) continue;
                code[text] = left - 1;
                found.Add(i + 1);
            }

            return found;
        }

        /// <summary>What stands behind the // of a line, or null. A /// line is documentation.</summary>
        static string? Commented(string line)
        {
            var text = line.Trim();
            return text.StartsWith("//", StringComparison.Ordinal) && !text.StartsWith("///", StringComparison.Ordinal) ? text.Substring(2).Trim() : null;
        }

        /// <summary>A brace alone says nothing.</summary>
        static bool IsCode(string text) => text.Any(char.IsLetter) && !text.StartsWith("//", StringComparison.Ordinal);
    }
}
