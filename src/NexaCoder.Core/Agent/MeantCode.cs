using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// The code a model names in the text before a call. An 8B model wrote "I need to use `CultureInfo.InvariantCulture`" and sent the old line as the new one,
    /// twice: copying old_string is easier for it than to change it. In 57 of 81 such edits its text said that something has to change.
    /// </summary>
    public static class MeantCode
    {
        const int MaxNames = 3;

        static readonly Regex Quoted = new(@"`([^`\r\n]{2,80})`", RegexOptions.Compiled);

        /// <summary>A name, with what it belongs to and with or without arguments: CultureInfo.InvariantCulture, ToString("F2").</summary>
        static readonly Regex Name = new(@"^(?:[A-Za-z_][A-Za-z0-9_]*(?:<[^<>]*>)?\??\.)*(?<last>[A-Za-z_][A-Za-z0-9_]*)(?:<[^<>]*>)?(?:\([^()]*\))?;?$", RegexOptions.Compiled);

        static readonly Regex FileName = new(@"\.(cs|csproj|sln|xaml|resx|config|json|xml|txt|md|csv)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        static readonly Regex Adds = new(
            @"\b(?:add|adding|insert|append|include)\b(?:\s+(?!to\b)[^\s.]+){0,4}\s+(?:tests?|test\s+cases?|cases?|methods?|propert(?:y|ies)|fields?|constructors?|overloads?|handlers?|class(?:es)?)\b" +
            @"|(?:테스트|케이스|메서드|메소드|속성|필드|생성자|클래스)[^.\n]{0,20}(?:추가|넣)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>Whether the text says that a member is added. A check or a line is added inside of one.</summary>
        public static bool SaysToAdd(string said) => Adds.IsMatch(Quoted.Replace(said ?? "", "$1"));

        /// <summary>The names in <paramref name="said"/> that <paramref name="code"/> does not have, in their order; without those of <paramref name="known"/>, which the text is only about.</summary>
        public static IReadOnlyList<string> Missing(string said, string code, Func<string, bool>? known = null)
        {
            var names = new List<string>();
            foreach (Match quoted in Quoted.Matches(said ?? ""))
            {
                var text = quoted.Groups[1].Value.Trim();
                if (FileName.IsMatch(text) || Name.Match(text) is not { Success: true } name) continue;
                var last = name.Groups["last"].Value;
                if (!last.Any(char.IsUpper) && last[0] != '_') continue; // old_string, build, decimal
                if (known?.Invoke(last) == true || Regex.IsMatch(code, @"(?<![A-Za-z0-9_])" + last + @"(?![A-Za-z0-9_])")) continue;
                if (!names.Contains(text)) names.Add(text);
                if (names.Count == MaxNames) break;
            }

            return names;
        }

        /// <summary>`A`, `B` and `C`.</summary>
        public static string List(IReadOnlyList<string> names)
        {
            var quoted = names.Select(n => "`" + n + "`").ToList();
            return quoted.Count < 2 ? string.Concat(quoted) : string.Join(", ", quoted.Take(quoted.Count - 1)) + " and " + quoted[quoted.Count - 1];
        }
    }
}
