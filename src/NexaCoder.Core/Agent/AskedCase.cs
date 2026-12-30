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
    /// "고객 이름에 그 글자가 들어 있는 주문만 보이고(대소문자 무시)", and the new code has Customer.Contains(SearchText). The words in the parentheses are what small models
    /// leave out, and a test of their own with "Kim" and "Kim" does not find it.
    /// </summary>
    public static class AskedCase
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        static readonly Regex Asked = new(
            @"대소문자(?:를|는|은)?\s*(?:무시(?!하지)|(?:구분|구별|가리)(?:을|를)?\s*(?:없이|(?:하지|지)\s*(?:않|말)|안\s*(?:하|함))|(?:상관|관계)\s*없)[가-힣]*" +
            @"|\bcase[- ]?insensitiv\w*|\b(?:ignor(?:e|es|ing)|regardless of|no matter the)\s+(?:the\s+)?(?:(?:upper|lower)[- ]?(?:and\s+lower[- ]?)?)?case\b", Options);

        static readonly Regex Folds = new(@"IgnoreCase|ToLower|ToUpper|CompareInfo|\(\?i\)|NOCASE|\bCOLLATE\b", RegexOptions.CultureInvariant);

        static readonly Regex Compares = new(@"\.(?:Contains|StartsWith|EndsWith|IndexOf|Equals)\((?!')[^()]*(?:\([^()]*\)[^()]*)*\)", RegexOptions.CultureInvariant);

        /// <summary>What to say when a request wants upper and lower case to be the same, a new line compares texts, and no changed file makes them the same; else null.</summary>
        public static string? Missing(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            if (Asked.Match(request) is not { Success: true } asked) return null;
            var code = files.Where(f => f.Exists && f.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !BugReproduction.IsTestFile(display(f.Target))).ToList();
            try
            {
                if (code.Any(f => Folds.IsMatch(TextFile.Read(f.Target).Text))) return null;
                foreach (var file in code)
                {
                    var before = new HashSet<string>(file.Original is null || !File.Exists(file.Original) ? Array.Empty<string>() : Lines(file.Original), StringComparer.Ordinal);
                    var lines = Lines(file.Target);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (before.Contains(lines[i]) || lines[i].StartsWith("//", StringComparison.Ordinal) || Compares.Match(lines[i]) is not { Success: true } compared) continue;
                        return $"The request says \"{asked.Value}\", and line {i + 1} of {display(file.Target)} tells \"a\" from \"A\": {compared.Value.TrimStart('.')}. " +
                               "Compare with StringComparison.OrdinalIgnoreCase: text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0 for a part (Contains takes no comparison in .NET Framework), string.Equals(a, b, StringComparison.OrdinalIgnoreCase) for a whole text.";
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // only a hint
            }

            return null;
        }

        static string[] Lines(string path) => TextFile.Read(path).Text.Split('\n').Select(l => l.Trim()).ToArray();
    }
}
