using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A request for tests that says how many things they are to check. Asked for a test of two things, an 8B model lost the second one when its first file was refused,
    /// wrote one test, and answered that both are checked.
    /// </summary>
    static class AskedTests
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        const string Things = @"가지|경우|케이스|상황|개(?:의)?\s*(?:단위\s*)?테스트|개를?\s*(?:확인|검사|검증)";

        static readonly Regex Count = new(
            @"(?<![가-힣\d.])(?<n>두|세|네|다섯|여섯|[2-9])\s*(?:" + Things + @")(?!\s*(?:중|가운데)\s*(?:하나|한))" +
            @"|테스트(?:를|는)?\s*(?<n>두|세|네|다섯|여섯|[2-9])\s*개" +
            @"|\b(?<n>two|three|four|five|six|[2-9])\s+(?:[a-z]+\s+){0,2}?(?:tests?|cases|things|scenarios|situations|conditions)\b", Options);

        static readonly Dictionary<string, int> Numbers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["두"] = 2, ["세"] = 3, ["네"] = 4, ["다섯"] = 5, ["여섯"] = 6, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6,
        };

        static readonly Regex Method = new(
            @"(?<attributes>(?:\[[^\[\]]*(?:\[[^\[\]]*\][^\[\]]*)*\]\s*)+)(?:(?:public|internal|private|protected|async|static|virtual|override)\s+)*(?:void|Task|ValueTask)\s+(?<name>\w+)\s*\(", RegexOptions.CultureInvariant);

        static readonly Regex IsTest = new(@"\[\s*(?:\w+\s*,\s*)*(?:Fact|Theory|Test|TestMethod|DataTestMethod|TestCase|StaFact|WpfFact)\s*[\](,]", RegexOptions.CultureInvariant);

        static readonly Regex Row = new(@"[\[,]\s*(?:InlineData|TestCase|DataRow)\s*\(", RegexOptions.CultureInvariant);

        /// <summary>A source of rows elsewhere: how many cases it has is not known.</summary>
        static readonly Regex Source = new(@"[\[,]\s*(?:MemberData|ClassData|TestCaseSource|DynamicData|ValueSource|Values)\s*\(", RegexOptions.CultureInvariant);

        /// <summary>How many things the tests of a request are to check, or null when it asks for something else or does not say.</summary>
        public static int? Asked(string request)
        {
            if (Recipes.KindOf(request) != "tests") return null;
            var counts = Count.Matches(request).Cast<Match>().Select(m => m.Groups["n"].Value).Select(n => Numbers.TryGetValue(n, out var known) ? known : int.Parse(n)).Distinct().ToList();
            return counts.Count == 1 ? counts[0] : null;
        }

        /// <summary>The test methods that are new in the changed files, and how many cases they are together; null when that cannot be counted.</summary>
        public static (IReadOnlyList<string> Names, int Cases)? Added(IEnumerable<ChangedFile> files)
        {
            var names = new List<string>();
            int cases = 0;
            foreach (var file in files.Where(f => f.Exists && f.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var before = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var (name, had, _) in In(file.Original is not null && File.Exists(file.Original) ? TextFile.Read(file.Original).Text : "")) before[name] = had;
                    foreach (var (name, has, open) in In(TextFile.Read(file.Target).Text))
                    {
                        bool old = before.TryGetValue(name, out int had);
                        if (open && !old) return null;
                        if (!old) names.Add(name);
                        cases += Math.Max(0, has - had);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }

            return (names, cases);
        }

        /// <summary>The tests from before the request that no changed file has any more, not even under another name.</summary>
        public static IReadOnlyList<string> Lost(IEnumerable<ChangedFile> files)
        {
            var before = new List<(string Name, string Code)>();
            var now = new List<(string Name, string Code)>();
            foreach (var file in files.Where(f => f.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    if (file.Original is not null && File.Exists(file.Original)) before.AddRange(Code(TextFile.Read(file.Original).Text));
                    if (file.Exists) now.AddRange(Code(TextFile.Read(file.Target).Text));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Array.Empty<string>();
                }
            }

            return before.Where(b => !now.Any(n => n.Name == b.Name || n.Code == b.Code)).Select(b => b.Name).Distinct().ToList();
        }

        /// <summary>The test methods of a file with their code, up to the next one: without the name, the spaces and the braces at the end.</summary>
        static IEnumerable<(string Name, string Code)> Code(string text)
        {
            var tests = Method.Matches(text).Cast<Match>().Where(m => IsTest.IsMatch(m.Groups["attributes"].Value)).ToList();
            for (int i = 0; i < tests.Count; i++)
            {
                int start = tests[i].Groups["name"].Index + tests[i].Groups["name"].Length, end = i + 1 < tests.Count ? tests[i + 1].Index : text.Length;
                yield return (tests[i].Groups["name"].Value, Regex.Replace(text.Substring(start, end - start), @"\s+", "").TrimEnd('}'));
            }
        }

        static IEnumerable<(string Name, int Cases, bool Open)> In(string text)
        {
            var code = string.Join("\n", TextFile.SplitLines(text).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            return Method.Matches(code).Cast<Match>().Select(m => (Name: m.Groups["name"].Value, Attributes: m.Groups["attributes"].Value)).Where(m => IsTest.IsMatch(m.Attributes))
                .Select(m => (m.Name, Math.Max(1, Row.Matches(m.Attributes).Count), Source.IsMatch(m.Attributes)));
        }
    }
}
