using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Two things about text that code writes, which can be seen without running it. A request for a CSV said that values with a double quote are quoted: an 8B model
    /// wrote a class without a single double quote in a string, answered that it is done, and said OK when it was shown the change. The same class wrote
    /// 1000 as 1000.00, which nobody asked for.
    /// </summary>
    static class AskedCharacters
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        /// <summary>The words for a character, its name for the model, and how it looks in the strings and characters of C# code.</summary>
        static readonly (Regex Words, string Name, Regex InCode)[] Characters =
        {
            (new(@"큰\s?따옴표|쌍\s?따옴표|\bdouble[- ]quot(?:e|es|ed|ation marks?)\b", Options), "double quote (\")",
                new(@"\\""|'""'|[@$]{1,2}""(?:[^""\n]|"""")*""""(?:[^""\n]|"""")*""|\\[ux](?:00)?22|\(char\)\s*(?:34|0x22)\b", RegexOptions.CultureInvariant)),
            (new(@"작은\s?따옴표|홑\s?따옴표|\bsingle[- ]quot(?:e|es|ed|ation marks?)\b", Options), "single quote (')", new(@"\\'|""[^""\n]*'[^""\n]*""", RegexOptions.CultureInvariant)),
            (new(@"탭(?:\s?문자|으로\s*(?:구분|나누|나눈|나눠))|\btab(?:[- ](?:separated|delimited)|\s+characters?)\b", Options), "tab (\\t)", new(@"\\t", RegexOptions.CultureInvariant)),
            (new(@"세미콜론으로\s*(?:구분|나누|나눈|나눠|이어|잇)|\bsemicolon[- ](?:separated|delimited)\b", Options), "semicolon (;)", new(@"';'|""[^""\n]*;[^""\n]*""", RegexOptions.CultureInvariant)),
        };

        /// <summary>The words are about the code itself then, not about text it writes.</summary>
        static readonly Regex AboutCode = new(@"컴파일|빌드\s*(?:오류|에러|실패)|문법|\bCS\d{4}\b|\bcompil|\bsyntax\b", Options);

        /// <summary>A method of other code that may do it: Quote(value), Escape(value).</summary>
        static readonly Regex Helper = new(@"\b(?<name>\w*(?:Quot|Escap)\w*)\s*\(", RegexOptions.CultureInvariant);

        /// <summary>What the request says about a character that no string of the changed code has, or null.</summary>
        public static string? Missing(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            var asked = Characters.Select(c => (Word: c.Words.Match(request), c.Name, c.InCode)).Where(c => c.Word.Success).ToList();
            if (asked.Count == 0 || AboutCode.IsMatch(request) || Recipes.KindOf(request) is not (Recipes.Feature or Recipes.Bug)) return null;
            var code = Code(files, display);
            if (code.Count == 0) return null;
            var all = string.Join("\n", code.Select(c => c.Text));
            foreach (var (word, name, inCode) in asked)
            {
                if (inCode.IsMatch(all)) continue;
                if (Helper.Matches(all).Cast<Match>().Any(m => !Regex.IsMatch(all, @"\b(?:string|String)\??\s+" + Regex.Escape(m.Groups["name"].Value) + @"\s*\("))) continue;
                return $"The request speaks of \"{word.Value}\", and no string or character in {string.Join(", ", code.Take(3).Select(c => c.Name))} has a {name}: that part of the request is not done. " +
                       "Read that sentence of the request again and write the code for it, unless other code that you call does it.";
            }

            return null;
        }

        static readonly Regex Rounds = new(@"\.ToString\(\s*""(?<format>[FN][0-9]|(?:#,#*)?0\.0+)""|\{[^{}""\n]*:(?<format>[FN][0-9]|(?:#,#*)?0\.0+)\}", Options);

        static readonly Regex ForPrograms = new(@"\bCSV\b|\bJSON\b|\bXML\b|파일(?:로|에)\s*(?:저장|내보|쓰|써|기록|출력)|내보내|내보낼|\bexport|\b(?:to|into) (?:a |the )?(?:text )?files?\b", Options);

        static readonly Regex Decimals = new(@"자리|소수\s*(?:첫|둘|셋|한|두|세|네|\d)|소수점\s*(?:이하|아래|첫|둘|셋|한|두|세|\d)|반올림|버림|올림|\bround|\bdecimals?\b|\bdigits?\b|\bplaces?\b|\btruncat|\b[FN]\d\b|\d\.\d", Options);

        /// <summary>A number that the change writes for another program with a fixed number of decimals, which the request does not give; or null.</summary>
        public static string? Rounding(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            if (!ForPrograms.IsMatch(request) || Decimals.IsMatch(request)) return null;
            foreach (var (name, text, before) in Code(files, display))
            {
                foreach (var match in Rounds.Matches(text).Cast<Match>())
                {
                    var format = match.Groups["format"].Value;
                    if (before.Contains(format)) continue; // the way this file does it already
                    int decimals = char.IsLetter(format[0]) ? format[1] - '0' : format.Length - format.IndexOf('.') - 1;
                    var sample = decimals == 0 ? "1.25 is written as 1" : $"1000 is written as 1000.{new string('0', decimals)}, and further decimals are lost";
                    return $"{name}: the format \"{format}\" changes the number: {sample}. The request gives no number of decimals, so write the value as it is, with ToString(CultureInfo.InvariantCulture).";
                }
            }

            return null;
        }

        /// <summary>The changed C# files that are no tests: the name, the code without its comments (the lines stay), and the code before the change.</summary>
        internal static List<(string Name, string Text, string Before)> Code(IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            var code = new List<(string, string, string)>();
            foreach (var file in files.Where(f => f.Exists && f.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !BugReproduction.IsTestFile(display(f.Target))))
            {
                try
                {
                    code.Add((display(file.Target), WithoutComments(TextFile.Read(file.Target).Text), file.Original is not null && File.Exists(file.Original) ? TextFile.Read(file.Original).Text : ""));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new List<(string, string, string)>(); // only a hint
                }
            }

            return code;
        }

        /// <summary>A string or a character, or a comment: a // inside a string begins none.</summary>
        static readonly Regex StringOrComment = new(@"(?<text>[@$]{0,2}@[@$]?""(?:[^""]|"""")*""|""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])+')|//[^\n]*|/\*.*?\*/", RegexOptions.CultureInvariant | RegexOptions.Singleline);

        static string WithoutComments(string text) => StringOrComment.Replace(text, m => m.Groups["text"].Success ? m.Value : new string('\n', m.Value.Count(c => c == '\n')));
    }
}
