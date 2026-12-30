using System;
using System.Collections.Generic;
using System.Linq;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// An edit whose old_string and new_string have the same line, and the file has another one there. The model remembers that line wrongly, and it does not want to change it: it
    /// wrote it down twice. So the line of the file stays, and the rest of the edit is made. In half of the runs with such an edit, an 8B model
    /// sent it once more, although the error showed the right line.
    /// </summary>
    static class FileLines
    {
        /// <summary>So many characters make a line worth to compare: not a brace, not "else".</summary>
        const int MinText = 5;

        const int MinLines = 3;
        const double MinAlike = 0.6;

        /// <summary>A line that stays: its number, the text in the file, and what the call had instead.</summary>
        public sealed record Line(int Number, string InFile, string Sent);

        /// <summary>The call with the lines of the file, or null when it is not clear where it belongs or whether such a line was to be changed.</summary>
        public static (string Old, string New, IReadOnlyList<Line> Kept)? Correct(string content, string oldText, string newText)
        {
            var file = content.Split('\n');
            var old = oldText.Split('\n');
            var code = newText.Split('\n');
            int first = Array.FindIndex(old, l => l.Trim().Length > 0), count = Array.FindLastIndex(old, l => l.Trim().Length > 0) - first + 1;
            if (first < 0 || count < MinLines || count > file.Length) return null;
            var wanted = old.Skip(first).Take(count).Select(l => l.Trim()).ToArray();
            var there = file.Select(l => l.Trim()).ToArray();

            int limit = Math.Max(1, count / 4), best = limit + 1, at = -1;
            for (int start = 0; start + count <= there.Length; start++)
            {
                int others = 0;
                for (int i = 0; i < count && others <= best; i++) others += string.Equals(there[start + i], wanted[i], StringComparison.Ordinal) ? 0 : 1;
                if (others > best) continue;
                at = others < best ? start : -1; // two places that are equally close: not clear which one
                best = others;
            }

            if (at < 0 || best == 0 || best > limit) return null;
            var kept = new List<Line>();
            int same = 0;
            for (int i = 0; i < count; i++)
            {
                if (there[at + i] == wanted[i])
                {
                    if (wanted[i].Length >= MinText) same++;
                    continue;
                }

                if (wanted[i].Length < MinText || there[at + i].Length < MinText || EditMatcher.Alike(wanted[i], there[at + i]) < MinAlike) return null;
                var places = Enumerable.Range(0, code.Length).Where(n => code[n].Trim() == wanted[i]).ToList();
                if (places.Count > 1) places.RemoveAll(n => !SameAround(n, i)); // the new code may have the line once more, in a test that is added
                if (places.Count != 1 || wanted.Count(l => l == wanted[i]) != 1) return null; // it is to be changed, or it is not clear which one
                kept.Add(new Line(at + i + 1, there[at + i], wanted[i]));
                old[first + i] = Indent(old[first + i]) + there[at + i];
                code[places[0]] = Indent(code[places[0]]) + there[at + i];
            }

            bool SameAround(int inCode, int inOld) =>
                (inOld == 0 || (inCode > 0 && code[inCode - 1].Trim() == wanted[inOld - 1])) && (inOld == count - 1 || (inCode + 1 < code.Length && code[inCode + 1].Trim() == wanted[inOld + 1]));

            if (same < 2 * best) return null;
            var (corrected, replacement) = (string.Join("\n", old), string.Join("\n", code));
            return EditMatcher.Find(content, corrected, replacement, replaceAll: false).Error is null ? (corrected, replacement, kept) : null;
        }

        /// <summary>What the model is told: it has to know that its call was not made to the letter.</summary>
        public static string Note(string display, IReadOnlyList<Line> kept) =>
            $"\n[note] old_string was not the code of {display} to the letter, and new_string had the same difference: {string.Join("; ", kept.Take(3).Select(k => $"line {k.Number} is `{k.InFile}`, not `{k.Sent}`"))}. " +
            $"{(kept.Count == 1 ? "That line stays as it is" : "Those lines stay as they are")} in the file, and the rest of the edit was made. To change {(kept.Count == 1 ? "it" : "them")}, send another edit.";

        static string Indent(string line) => line.Substring(0, line.Length - line.TrimStart().Length);
    }
}
