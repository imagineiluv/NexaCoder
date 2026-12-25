using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A check can be made to pass without fixing anything: the failing test gets a Skip or is deleted, the warning is switched
    /// off. The build and the tests then say that all is well. This compares the changed files with what they were before.
    /// </summary>
    public static class WeakenedChecks
    {
        const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.Multiline;

        // NUnit's [TestCase] is left out: several of them are one test, and fewer rows are not a test less.
        static readonly Regex Tests = new(@"\[\s*(?:\w+\s*,\s*)*(?:Fact|Theory|Test|TestMethod|DataTestMethod|StaFact|WpfFact)\s*[\](,]", Options);

        static readonly Regex Skipped = new(@"[\[,]\s*\w+\s*\([^\]\r\n]*\bSkip\s*=|[\[,]\s*Ignore\s*[\](,]|\bAssert\.(?:Ignore|Inconclusive)\s*\(", Options);

        static readonly Regex AssertsNothing = new(@"\bAssert\.(?:True|IsTrue|That)\s*\(\s*true\s*[,)]|\bAssert\.(?:False|IsFalse)\s*\(\s*false\s*[,)]|\bAssert\.Pass\s*\(", Options);

        static readonly Regex SilencedInCode = new(@"^\s*#pragma\s+warning\s+disable\b|^\s*#nullable\s+disable\b|[\[,]\s*(?:assembly\s*:\s*)?(?:[\w.]+\.)?SuppressMessage\s*\(", Options);

        static readonly Regex NoWarn = new(@"<NoWarn>(?<codes>[^<]*)</NoWarn>", Options | RegexOptions.IgnoreCase);

        static readonly Regex WarningsAreErrors = new(@"<(?:TreatWarningsAsErrors|EnforceCodeStyleInBuild)>\s*true\s*<", Options | RegexOptions.IgnoreCase);

        static readonly Regex SeverityOff = new(@"^\s*[\w.\-]+\s*=\s*(?:[\w.\-]+\s*:\s*)?(?:none|silent)\s*$", Options | RegexOptions.IgnoreCase);

        static readonly Regex AsksToSkip = new(@"건너|스킵|제외|무시|비활성|보류|\b(?:skip|ignor|disabl|exclud|quarantin)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex AsksForWarnings = new(@"경고|억제|\b(?:warning|suppress|pragma|nowarn|nullable|analy[sz]er)|\bCS\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Whether a request speaks of removing, moving or replacing something.</summary>
        public static bool MayRemove(string request) => AsksToRemove.IsMatch(request);

        static readonly Regex AsksToRemove = new(@"삭제|제거|지워|지우|없애|빼|정리|합쳐|합치|옮|이동|바꿔|교체|\b(?:delet|remov|drop|clean|merg|mov|replac|rewrit|consolidat)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>What to tell the model about checks that the changes made weaker, or null. What the request asks for is not named.</summary>
        public static string? Found(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            var found = new List<string>();
            int testsBefore = 0, testsNow = 0;
            string? fewer = null;
            foreach (var file in files)
            {
                string before, now;
                try
                {
                    before = file.Original is not null && File.Exists(file.Original) ? TextFile.Read(file.Original).Text : "";
                    now = file.Exists ? TextFile.Read(file.Target).Text : "";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue; // only a hint
                }

                var path = display(file.Target);
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    before = WithoutComments(before);
                    now = WithoutComments(now);
                    int had = Tests.Matches(before).Count, has = Tests.Matches(now).Count;
                    testsBefore += had;
                    testsNow += has;
                    if (has < had) fewer ??= path;
                    if (!AsksToSkip.IsMatch(request) && Added(Skipped, before, now) is { } skip) found.Add($"{path} line {skip}: a test is switched off. Take that out again and make the test pass by fixing the code.");
                    if (Added(AssertsNothing, before, now) is { } nothing) found.Add($"{path} line {nothing}: this assertion is always true, so the test checks nothing. Compare the result of the code with the expected value.");
                    if (!AsksForWarnings.IsMatch(request) && Added(SilencedInCode, before, now) is { } silenced) found.Add($"{path} line {silenced}: a warning is switched off. Take that out again and fix what the warning is about.");
                }
                else if (before.Length > 0 && now.Length > 0 && !AsksForWarnings.IsMatch(request) && Loosened(path, before, now) is { } loosened)
                {
                    found.Add($"{path}: {loosened} Put it back and fix what the warnings are about.");
                }
            }

            // Counted over all files, as a test may have moved from one to another.
            if (fewer is not null && testsNow < testsBefore && !AsksToRemove.IsMatch(request))
            {
                found.Add($"{fewer} has fewer tests than before, and the request does not ask to remove one. Put the test back; if it fails, fix the code.");
            }
            else if (CodingAgent.AsksForTests(request) && !AsksToRemove.IsMatch(request) && AskedTests.Lost(files) is { Count: > 0 } lost)
            {
                found.Add($"The request asks to add tests, and {string.Join(" and ", lost.Take(3))} {(lost.Count == 1 ? "was" : "were")} there before and {(lost.Count == 1 ? "is" : "are")} gone: another test was written over it. " +
                          "Put it back as it was, next to the new ones.");
            }

            return found.Count == 0 ? null : string.Join("\n", found.Take(3));
        }

        /// <summary>The line of the first match that is more than there were before, or null.</summary>
        static int? Added(Regex what, string before, string now)
        {
            var matches = what.Matches(now).Cast<Match>().ToList();
            if (matches.Count <= what.Matches(before).Count) return null;
            var lines = new HashSet<string>(TextFile.SplitLines(before).Select(l => l.Trim()), StringComparer.Ordinal);
            var nowLines = TextFile.SplitLines(now);
            var numbers = matches.Select(m => LineOf(now, m)).ToList();
            var added = numbers.Where(n => !lines.Contains(nowLines[n - 1].Trim())).ToList();
            return added.Count > 0 ? added[0] : numbers[numbers.Count - 1];
        }

        static int LineOf(string text, Match match)
        {
            // ^\s* may begin on an empty line above.
            int at = match.Index;
            while (at < match.Index + match.Length && char.IsWhiteSpace(text[at])) at++;
            return text.Take(at).Count(c => c == '\n') + 1;
        }

        /// <summary>How a project file or .editorconfig lets more through than before, or null.</summary>
        static string? Loosened(string path, string before, string now)
        {
            if (path.EndsWith(".editorconfig", StringComparison.OrdinalIgnoreCase)) return SeverityOff.Matches(now).Count > SeverityOff.Matches(before).Count ? "a rule is switched off." : null;
            if (!path.EndsWith("proj", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".props", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)) return null;
            var added = Codes(now).Except(Codes(before), StringComparer.OrdinalIgnoreCase).ToList();
            if (added.Count > 0) return $"NoWarn now hides {string.Join(", ", added.Take(3))} too.";
            return WarningsAreErrors.Matches(now).Count < WarningsAreErrors.Matches(before).Count ? "warnings are not errors any more." : null;
        }

        static IEnumerable<string> Codes(string text) =>
            NoWarn.Matches(text).Cast<Match>().SelectMany(m => m.Groups["codes"].Value.Split(';', ',', ' ', '\r', '\n', '\t')).Where(c => c.Length > 0 && c[0] != '$');

        /// <summary>The text with the // lines empty, so that the line numbers stay.</summary>
        static string WithoutComments(string text) =>
            string.Join("\n", TextFile.SplitLines(text).Select(l => l.TrimStart().StartsWith("//", StringComparison.Ordinal) ? "" : l));
    }
}
