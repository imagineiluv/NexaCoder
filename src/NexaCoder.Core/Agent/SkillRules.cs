using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// The rules of the project's own skills that the model read for a request, for the review of its changes. An 8B model opened the list of
    /// addresses, wrote "D340, in tenths of a degree" into its answer, and returned the value as it was; the review had only the request to compare with.
    /// </summary>
    public sealed class SkillRules
    {
        const int MaxLines = 6;
        const int MaxOthers = 2;
        const int MaxChars = 900;
        const int MaxLineChars = 240;

        static readonly Regex Header = new(@"^\[(?<name>[^\],]+)(?:, (?<part>[^\]]+))?\]$", RegexOptions.CultureInvariant);

        /// <summary>D340, PlcTimeoutException, _reader, MAX_COUNT: what is not in a rule by chance.</summary>
        static readonly Regex Concrete = new(@"(?<![A-Za-z0-9_])(?:[A-Za-z_]+[0-9]+[A-Za-z0-9_]*|[A-Z]+[a-z0-9]+(?:[A-Z][A-Za-z0-9]*)+|_[a-z]\w*|[A-Z]+_[A-Z0-9_]+)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);

        static readonly Regex Word = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[가-힣]{2,}", RegexOptions.CultureInvariant);

        /// <summary>Words that rules and code share without being about the same.</summary>
        static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
        {
            "class", "public", "private", "static", "return", "value", "values", "with", "from", "that", "this", "when", "void", "string", "system", "using", "namespace", "never", "null", "throw", "exception", "read", "write",
        };

        readonly List<(string Name, string? Part, string Line)> _lines = new();

        /// <summary>Takes in a text that the model was given: a note with skills, or what the tool skill returned.</summary>
        /// <param name="isOwn">Whether a skill of this name is one of the project or the user. The built-in ones hold for any code.</param>
        public void Add(string text, Func<string, bool> isOwn)
        {
            string? name = null, part = null;
            foreach (var line in text.Replace("\r", "").Split('\n').Select(l => l.Trim()))
            {
                if (Header.Match(line) is { Success: true } header)
                {
                    name = header.Groups["name"].Value;
                    part = header.Groups["part"].Success ? header.Groups["part"].Value : null;
                    if (!isOwn(name)) name = null;
                    continue;
                }

                var rule = line.TrimStart('-', '*', ' ');
                if (name is null || rule.Length < 4 || line[0] is '#' or '`' || line.StartsWith("... ", StringComparison.Ordinal) || line.StartsWith("More of ", StringComparison.Ordinal)) continue;
                if (!_lines.Any(l => l.Line == rule)) _lines.Add((name, part, rule));
            }
        }

        /// <summary>The rules to compare a change with, or null when none was read: first those that name something in the new code, then the first ones of the skill.</summary>
        /// <param name="added">The lines that the change added.</param>
        public string? For(string added)
        {
            if (_lines.Count == 0) return null;
            var names = new HashSet<string>(Concrete.Matches(added).Cast<Match>().Select(m => m.Value), StringComparer.OrdinalIgnoreCase);
            var words = new HashSet<string>(Words(added), StringComparer.OrdinalIgnoreCase);
            var scored = _lines.Select((l, i) => (Rule: l, Index: i, Score: 3 * Concrete.Matches(l.Line).Cast<Match>().Count(m => names.Contains(m.Value)) + Words(l.Line).Distinct(StringComparer.OrdinalIgnoreCase).Count(words.Contains))).ToList();
            var about = scored.Where(s => s.Score > 0).OrderByDescending(s => s.Score).Take(MaxLines).ToList();
            if (about.Count == 0) return null; // read for something else
            var chosen = about.Concat(scored.Where(s => s.Score == 0 && s.Rule.Part is null).Take(Math.Min(MaxOthers, MaxLines - about.Count))).OrderBy(s => s.Index).ToList();
            var text = new List<string>();
            foreach (var (rule, _, _) in chosen)
            {
                var line = "- " + (rule.Part is null ? "" : $"({rule.Part}) ") + (rule.Line.Length > MaxLineChars ? rule.Line.Substring(0, MaxLineChars) + "..." : rule.Line);
                if (text.Sum(t => t.Length) + line.Length <= MaxChars) text.Add(line);
            }

            return text.Count == 0 ? null
                : $"Rules of this project for such code, which you read before ({string.Join(", ", chosen.Select(c => c.Rule.Name).Distinct())}). Compare the changes with each of them, and correct what does not follow it:\n" + string.Join("\n", text);
        }

        static IEnumerable<string> Words(string text) => Word.Matches(text).Cast<Match>().Select(m => m.Value).Where(w => (w.Length >= 4 || w[0] >= '가') && !Common.Contains(w));
    }
}
