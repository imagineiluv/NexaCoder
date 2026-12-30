using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NexaCoder.Tools.Editing
{
    public sealed class EditMatch
    {
        public List<(int Start, int Length)> Spans { get; } = new();
        public string Replacement { get; set; } = "";
        public string Strategy { get; set; } = "";

        /// <summary>Spans cover whole lines (fuzzy strategies); an empty replacement then removes the line break too.</summary>
        public bool LineBased { get; set; }

        public string? Error { get; set; }

        /// <summary>The line of the occurrence that near_line picked out of several.</summary>
        public int? ChosenLine { get; set; }
    }

    /// <summary>
    /// Locates old_string in a file. Small models rarely reproduce text byte-for-byte, so after an exact search it
    /// tries progressively looser strategies: line-number prefixes removed, per-line whitespace differences
    /// ignored, over-escaped text decoded. A match is only used when it is unique (or replace_all is set);
    /// when nothing matches, the error shows the most similar region of the file.
    /// All text is expected with "\n" line endings.
    /// </summary>
    public static class EditMatcher
    {
        static readonly Regex LineNumberPrefix = new(@"^\s*\d+(?:\| ?|: |\t|→)", RegexOptions.CultureInvariant);
        static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

        /// <param name="nearLine">Of several places, takes the one closest to this line (unless <paramref name="replaceAll"/>).</param>
        public static EditMatch Find(string content, string oldText, string newText, bool replaceAll, int? nearLine = null)
        {
            var match = FindAll(content, oldText, newText);
            if (match.Spans.Count < 2 || replaceAll) return match;
            var lines = match.Spans.Select(s => LineNumberAt(content, s.Start)).ToList();
            if (nearLine is int near)
            {
                int best = lines.Min(l => Math.Abs(l - near));
                var closest = Enumerable.Range(0, lines.Count).Where(i => Math.Abs(lines[i] - near) == best).ToList();
                if (closest.Count == 1)
                {
                    var span = match.Spans[closest[0]];
                    match.ChosenLine = lines[closest[0]];
                    match.Spans.Clear();
                    match.Spans.Add(span);
                    return match;
                }
            }

            match.Error = $"old_string matches {match.Spans.Count} places (lines {string.Join(", ", lines.Take(10))}). " +
                          "Set near_line to the line you mean, include more surrounding lines to make it unique, or set replace_all=true to change every occurrence.";
            return match;
        }

        static EditMatch FindAll(string content, string oldText, string newText)
        {
            var match = TryExact(content, oldText, newText, "exact");
            if (match is not null) return match;

            if (HasLineNumbers(oldText))
            {
                var o = StripLineNumbers(oldText);
                var n = HasLineNumbers(newText) ? StripLineNumbers(newText) : newText;
                match = TryExact(content, o, n, "line-numbers-removed")
                    ?? TryLines(content, o, n, TrimLine, "line-numbers-removed, trimmed");
                if (match is not null) return match;
            }

            match = TryLines(content, oldText, newText, TrimLine, "trimmed lines")
                ?? TryLines(content, oldText, newText, CollapseSpaces, "whitespace-normalized")
                ?? TryLines(content, oldText, newText, RemoveSpaces, "whitespace-ignored");
            if (match is not null) return match;

            if (LooksOverEscaped(oldText, content))
            {
                var o = Unescape(oldText);
                var n = Unescape(newText);
                match = TryExact(content, o, n, "unescaped") ?? TryLines(content, o, n, TrimLine, "unescaped, trimmed");
                if (match is not null) return match;
            }

            match = TryOtherLines(content, oldText, newText);
            if (match is not null) return match;

            // "item": "STATE" as the last line of old_string, and "item": "STATE", in the file: found when the spaces are the same, so also when they are not.
            match = TryLines(content, oldText, newText, TrimLine, "trimmed lines, the end of the last one kept", openEnd: true);
            return match ?? new EditMatch { Error = NotFoundMessage(content, oldText) };
        }

        public static string Apply(string content, EditMatch match)
        {
            var sb = new StringBuilder(content);
            foreach (var (start, length) in match.Spans.OrderByDescending(s => s.Start))
            {
                int len = length;
                if (match.LineBased && match.Replacement.Length == 0 && start + len < sb.Length && sb[start + len] == '\n') len++;
                sb.Remove(start, len).Insert(start, match.Replacement);
            }

            return sb.ToString();
        }

        /// <summary>
        /// Small models often write the lines that follow old_string (or stand before it) once more into new_string, mostly a
        /// closing brace. The text without them, when they are there and <paramref name="valid"/> holds for it; else null.
        /// </summary>
        public static string? WithoutRepeatedLines(string content, EditMatch match, Func<string, bool> valid)
        {
            if (match.Spans.Count != 1) return null;
            var (start, length) = match.Spans[0];
            int end = start + length;
            var replacement = match.Replacement;
            if (length > 0 && content[end - 1] == '\n')
            {
                if (!replacement.EndsWith('\n')) return null;
                replacement = replacement.Substring(0, replacement.Length - 1);
                end--;
            }

            var lines = replacement.Split('\n');
            var before = content.Substring(0, start).Split('\n');
            var after = content.Substring(end).Split('\n');

            // Only whole lines: nothing but white space between the edge of old_string and the end of its line.
            bool wholeStart = before[before.Length - 1].Trim().Length == 0, wholeEnd = after[0].Trim().Length == 0;
            for (int count = Math.Min(MaxRepeatedLines, lines.Length - 1); count > 0; count--)
            {
                if (wholeEnd && Same(lines.Skip(lines.Length - count), after.Skip(1).Take(count)) && Try(string.Join("\n", lines.Take(lines.Length - count))) is { } tail) return tail;
                if (!wholeStart || before.Length - 1 < count || !Same(lines.Take(count), before.Skip(before.Length - 1 - count).Take(count))) continue;

                // When old_string starts after the indentation, that is still there.
                var rest = string.Join("\n", lines.Skip(count));
                if (Try(before[before.Length - 1].Length > 0 ? rest.TrimStart(' ', '\t') : rest) is { } head) return head;
            }

            return null;

            static bool Same(IEnumerable<string> a, IEnumerable<string> b) => a.Any(l => l.Trim().Length > 0) && a.Select(TrimLine).SequenceEqual(b.Select(TrimLine));

            string? Try(string text)
            {
                var updated = content.Substring(0, start) + text + content.Substring(end);
                return valid(updated) ? updated : null;
            }
        }

        const int MaxClosingLines = 3;

        /// <summary>
        /// The other way round: old_string goes on to the brace that closes the class, and new_string, with a method more, ends before it. Told that a } is
        /// missing, an 8B model looked for one too many and did not send the edit again. The text with the last lines of old_string that only close
        /// something kept after new_string, when <paramref name="valid"/> holds for it; else null.
        /// </summary>
        public static string? WithClosingLines(string content, EditMatch match, Func<string, bool> valid)
        {
            if (match.Spans.Count != 1) return null;
            var (start, length) = match.Spans[0];
            var old = content.Substring(start, length);
            var lines = old.TrimEnd('\n').Split('\n');
            for (int count = 1; count <= MaxClosingLines && count < lines.Length && Closes(lines[lines.Length - count]); count++)
            {
                var closing = "\n" + string.Join("\n", lines.Skip(lines.Length - count)) + (old.EndsWith('\n') ? "\n" : "");
                var updated = content.Substring(0, start) + match.Replacement.TrimEnd('\n') + closing + content.Substring(start + length);
                if (valid(updated)) return updated;
            }

            return null;

            static bool Closes(string line) => line.Trim() is { Length: > 0 } text && text.All(c => c is '}' or ')' or ']' or ';' or ',');
        }

        const int MaxRepeatedLines = 60;
        const int MaxBrackets = 2;

        /// <summary>
        /// Small models drop a closing bracket in a long line, and send the same text again however often they read it. When the
        /// text is in one place only and differs from the file in one or two brackets, this is the content with the change made
        /// there and the brackets of the file kept, provided <paramref name="valid"/> holds for it; else null.
        /// </summary>
        public static string? DespiteBrackets(string content, string oldText, string newText, Func<string, bool> valid)
        {
            if (LongestLine(oldText).Length < OtherFiles.MinLine) return null;
            int[]? at = null;
            for (int start = content.IndexOf(oldText[0]); start >= 0; start = content.IndexOf(oldText[0], start + 1))
            {
                if (WalkBrackets(content, start, oldText) is not { } found) continue;
                if (at is not null) return null;
                at = found;
            }

            if (at is null) return null;

            // Only what differs between old_string and new_string is written: both have the same bracket missing.
            int same = 0, shorter = Math.Min(oldText.Length, newText.Length), tail = 0;
            while (same < shorter && oldText[same] == newText[same]) same++;
            while (tail < shorter - same && oldText[oldText.Length - 1 - tail] == newText[newText.Length - 1 - tail]) tail++;
            int end = oldText.Length - tail;
            var changed = newText.Substring(same, newText.Length - tail - same);

            int After(int index)
            {
                for (int i = index; i >= 0; i--)
                {
                    if (at[i] >= 0) return at[i] + 1;
                }

                return at.First(p => p >= 0);
            }

            // The missing bracket can stand right where the change begins: before it or after it.
            int from = After(same - 1), next = same < at.Length && at[same] >= 0 ? at[same] : from;
            return Try(from, Math.Max(from, After(end - 1)), changed)
                ?? Try(next, Math.Max(next, After(end - 1)), changed)
                ?? Try(at.First(p => p >= 0), After(at.Length - 1), newText); // new_string has the bracket that old_string lacks

            string? Try(int first, int last, string text)
            {
                var updated = content.Substring(0, first) + text + content.Substring(last);
                return updated != content && valid(updated) ? updated : null;
            }
        }

        /// <summary>Where each character of <paramref name="text"/> is in the content from <paramref name="start"/> on (-1: a bracket that is not there), or null when more than brackets differ.</summary>
        static int[]? WalkBrackets(string content, int start, string text)
        {
            var at = new int[text.Length];
            int pos = start, differences = 0;
            for (int i = 0; i < text.Length;)
            {
                if (pos < content.Length && content[pos] == text[i]) at[i++] = pos++;
                else if (++differences > MaxBrackets) return null;
                else if (pos < content.Length && IsBracket(content[pos])) pos++;
                else if (IsBracket(text[i])) at[i++] = -1;
                else return null;
            }

            return at;
        }

        static bool IsBracket(char c) => c is '(' or ')' or '[' or ']' or '{' or '}';

        static EditMatch? TryExact(string content, string oldText, string newText, string strategy)
        {
            if (oldText.Length == 0) return null;
            var match = new EditMatch { Strategy = strategy, Replacement = newText };
            int index = 0;
            while ((index = content.IndexOf(oldText, index, StringComparison.Ordinal)) >= 0)
            {
                match.Spans.Add((index, oldText.Length));
                index += oldText.Length;
            }

            return match.Spans.Count > 0 ? match : null;
        }

        /// <param name="openEnd">The last line may go on in the file with a comma, a semicolon or closing brackets, which stay; for a <paramref name="normalize"/> that only trims.</param>
        static EditMatch? TryLines(string content, string oldText, string newText, Func<string, string> normalize, string strategy, bool openEnd = false)
        {
            var oldLines = TrimBlankEdges(oldText.Split('\n'));
            if (oldLines.Length == 0 || oldLines.All(l => normalize(l).Length == 0)) return null;
            if (openEnd && (oldLines.Length < 2 || newText.Trim().Length == 0)) return null;

            var lines = content.Split('\n');
            var starts = new int[lines.Length];
            for (int i = 0, pos = 0; i < lines.Length; i++)
            {
                starts[i] = pos;
                pos += lines[i].Length + 1;
            }

            var target = oldLines.Select(normalize).ToArray();
            var normalized = new string?[lines.Length];
            string Norm(int i) => normalized[i] ??= normalize(lines[i]);

            var match = new EditMatch { Strategy = strategy, LineBased = true };
            int firstLine = -1;
            for (int i = 0; i + target.Length <= lines.Length; i++)
            {
                bool ok = true;
                int last = i + target.Length - 1;
                for (int k = 0; k < target.Length && ok; k++) ok = Norm(i + k) == target[k] || (openEnd && i + k == last && GoesOn(Norm(last), target[k]));
                if (!ok) continue;
                int end = lines[last].Length;
                if (openEnd)
                {
                    var more = Norm(last).Substring(target[target.Length - 1].Length);
                    end = lines[last].TrimEnd().Length - (newText.TrimEnd().EndsWith(more, StringComparison.Ordinal) ? 0 : more.Length);
                }

                match.Spans.Add((starts[i], starts[last] + end - starts[i]));
                if (firstLine < 0) firstLine = i;
                i = last;
            }

            if (match.Spans.Count == 0) return null;

            var replacementLines = TrimBlankEdges(newText.Split('\n'));
            match.Replacement = Reindent(
                string.Join("\n", replacementLines),
                LeadingWhitespace(oldLines),
                LeadingWhitespace(lines.SubArray(firstLine, (firstLine + oldLines.Length))));
            return match;
        }

        /// <summary>
        /// The same text with other line breaks: "this.amountColumn\n});" for "this.amountColumn});" of a designer file. The refusal said that it is not there "even ignoring whitespace
        /// differences", and showed the model the lines it had sent. Whole lines only, in one place only, and what the edit does not change stays as the file has it.
        /// </summary>
        static EditMatch? TryOtherLines(string content, string oldText, string newText)
        {
            const int MinLength = 20;
            var wanted = RemoveSpaces(oldText);
            if (wanted.Length < MinLength || !oldText.Trim().Contains('\n')) return null;
            var bare = new StringBuilder(content.Length);
            var places = new List<int>(content.Length); // where each character that is no space is in the file
            for (int i = 0; i < content.Length; i++)
            {
                if (char.IsWhiteSpace(content[i])) continue;
                bare.Append(content[i]);
                places.Add(i);
            }

            var all = bare.ToString();
            int at = all.IndexOf(wanted, StringComparison.Ordinal);
            if (at < 0 || all.IndexOf(wanted, at + 1, StringComparison.Ordinal) >= 0) return null;
            int first = places[at], last = places[at + wanted.Length - 1];
            int start = first == 0 ? 0 : content.LastIndexOf('\n', first - 1) + 1, end = content.IndexOf('\n', last);
            if (end < 0) end = content.Length;
            if (content.Substring(start, first - start).Trim().Length > 0 || content.Substring(last + 1, end - last - 1).Trim().Length > 0) return null;

            // Only the lines that differ between old_string and new_string are written; those around them have a counterpart in the file.
            string[] old = TrimBlankEdges(oldText.Split('\n')), now = TrimBlankEdges(newText.Split('\n'));
            int same = 0, shorter = Math.Min(old.Length, now.Length), tail = 0;
            while (same < shorter && RemoveSpaces(old[same]) == RemoveSpaces(now[same])) same++;
            while (tail < shorter - same && RemoveSpaces(old[old.Length - 1 - tail]) == RemoveSpaces(now[now.Length - 1 - tail])) tail++;
            int before = old.Take(same).Sum(l => RemoveSpaces(l).Length), after = old.Skip(old.Length - tail).Sum(l => RemoveSpaces(l).Length);

            int from = before == 0 ? start : content.IndexOf('\n', places[at + before - 1]) + 1;
            int to = after == 0 ? end + 1 : content.LastIndexOf('\n', places[at + wanted.Length - after]) + 1;
            var written = now.Skip(same).Take(now.Length - same - tail).ToArray();
            if (from == 0 && before > 0 || to < from || content.Substring(from, Math.Max(0, Math.Min(to, content.Length) - from)) is var region && RemoveSpaces(region) != RemoveSpaces(string.Concat(old.Skip(same).Take(old.Length - same - tail)))) return null;

            var match = new EditMatch { Strategy = "other line breaks" };
            var text = Reindent(string.Join("\n", written), LeadingWhitespace(old), LeadingWhitespace(new[] { content.Substring(start, end - start) }));
            bool isLast = to > content.Length;
            match.Spans.Add((from, Math.Min(to, content.Length) - from));
            match.Replacement = written.Length == 0 ? "" : text + (isLast ? "" : "\n");
            return match;
        }

        /// <summary>Shifts replacement lines from the indentation the model used to the indentation in the file.</summary>
        static string Reindent(string text, string modelIndent, string fileIndent)
        {
            if (modelIndent == fileIndent || text.Length == 0) return text;
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Trim().Length == 0) continue;
                lines[i] = line.StartsWith(modelIndent, StringComparison.Ordinal)
                    ? fileIndent + line.Substring(modelIndent.Length)
                    : fileIndent + line.TrimStart();
            }

            return string.Join("\n", lines);
        }

        static string LeadingWhitespace(IEnumerable<string> lines)
        {
            var first = lines.FirstOrDefault(l => l.Trim().Length > 0) ?? "";
            return first.Substring(0, (first.Length - first.TrimStart().Length));
        }

        static string[] TrimBlankEdges(string[] lines)
        {
            int start = 0, end = lines.Length;
            while (start < end && lines[start].Trim().Length == 0) start++;
            while (end > start && lines[end - 1].Trim().Length == 0) end--;
            return lines.SubArray(start, end);
        }

        static bool GoesOn(string line, string start) => line.StartsWith(start, StringComparison.Ordinal) && line.Skip(start.Length).All(c => c is ',' or ';' or ')' or ']' or '}');

        static string TrimLine(string line) => line.Trim();

        static string CollapseSpaces(string line) => Spaces.Replace(line, " ").Trim();

        static string RemoveSpaces(string line) => Spaces.Replace(line, "");

        static bool HasLineNumbers(string text)
        {
            var lines = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
            return lines.Count > 0 && lines.All(l => LineNumberPrefix.IsMatch(l));
        }

        static string StripLineNumbers(string text) =>
            string.Join("\n", text.Split('\n').Select(l => LineNumberPrefix.Replace(l, "", 1)));

        internal static bool LooksOverEscaped(string oldText, string content) =>
            (oldText.Contains("\\n") && !content.Contains("\\n"))
            || (oldText.Contains("\\t") && !content.Contains("\\t"))
            || (oldText.Contains("\\\"") && !content.Contains("\\\""));

        internal static string Unescape(string s) => s.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\"", "\"");

        internal static int LineNumberAt(string content, int index)
        {
            int line = 1;
            for (int i = 0; i < index && i < content.Length; i++)
            {
                if (content[i] == '\n') line++;
            }

            return line;
        }

        /// <summary>The longest line of old_string as it would be in a file: without a line number and the white space around it.</summary>
        internal static string LongestLine(string oldText) =>
            (HasLineNumbers(oldText) ? StripLineNumbers(oldText) : oldText).Split('\n').Select(l => l.Trim()).OrderByDescending(l => l.Length).First();

        static string NotFoundMessage(string content, string oldText)
        {
            var oldLines = oldText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (oldLines.Length == 0) return "old_string is empty or only whitespace.";

            var lines = content.Split('\n');
            int best = -1;
            double bestScore = 0;
            var anchor = Bigrams(oldLines[0]);
            for (int i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.Length == 0) continue;
                double score = Dice(anchor, Bigrams(trimmed));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }

            // The first line alone does not tell: every test begins with [Fact].
            if (best >= 0 && bestScore >= 0.5) best = Closest(lines, oldLines, bestScore);

            var sb = new StringBuilder("old_string was not found in the file, even ignoring whitespace differences.");
            if (best >= 0 && bestScore >= 0.5)
            {
                int from = Math.Max(0, best - 2);
                int to = Math.Min(lines.Length - 1, best + oldLines.Length + 1);
                sb.Append($" The most similar text starts at line {best + 1}:\n");
                for (int i = from; i <= to; i++)
                {
                    var line = lines[i].Length > 200 ? lines[i].Substring(0, 200) + "..." : lines[i];
                    sb.Append($"{i + 1,5}| {line}\n");
                }
            }

            sb.Append("Read the file again and copy old_string exactly as it appears, without the line-number prefix.");
            return sb.ToString();
        }

        /// <summary>Of the places whose first line is as close as the best one, the one where most of the other lines are.</summary>
        static int Closest(string[] lines, string[] oldLines, double score)
        {
            var anchor = Bigrams(oldLines[0]);
            int best = -1, most = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (Dice(anchor, Bigrams(lines[i].Trim())) < score) continue;
                var near = new HashSet<string>(lines.Skip(i + 1).Take(oldLines.Length + 3).Select(l => l.Trim()));
                int found = oldLines.Skip(1).Count(near.Contains);
                if (found > most) (best, most) = (i, found);
            }

            return best;
        }

        /// <summary>How alike two lines are, from 0 to 1.</summary>
        internal static double Alike(string a, string b) => Dice(Bigrams(a), Bigrams(b));

        static HashSet<int> Bigrams(string s)
        {
            if (s.Length > 300) s = s.Substring(0, 300);
            var set = new HashSet<int>();
            for (int i = 0; i + 1 < s.Length; i++) set.Add((s[i] << 16) | s[i + 1]);
            return set;
        }

        static double Dice(HashSet<int> a, HashSet<int> b)
        {
            if (a.Count == 0 || b.Count == 0) return 0;
            int common = a.Count(b.Contains);
            return 2.0 * common / (a.Count + b.Count);
        }
    }
}
