using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// A test that was there before the request fails: the lines the request took out of the code it tests. An 8B model wrote a class again to give it an interface, and
    /// "new Dictionary&lt;string, int&gt;(StringComparer.OrdinalIgnoreCase)" became "new()". It read the failing test and the class, saw nothing wrong in either, and gave up.
    /// </summary>
    static class TookOut
    {
        const int MaxFiles = 2;
        const int MaxLines = 8;
        const int MaxLineLength = 160;

        static readonly Regex TypeName = new(@"\b(?:class|struct|record|interface|enum)\s+(?<name>[\p{L}_]\w*)", RegexOptions.CultureInvariant);

        /// <summary>The note for a failed test run; null when the request changed the tests themselves, or took nothing out.</summary>
        public static string? Describe(ToolContext context, CheckReport report)
        {
            if (report.Outcome != CheckOutcome.Failed || report.Tests is not { Failures: { Count: > 0 } failures }) return null;
            try
            {
                var changes = ChangedFile.In(context.Backups, context.Backups.CurrentTurn);
                foreach (var failure in failures.Take(5))
                {
                    // The outermost place of the trace is the test; what it calls comes before.
                    var places = BuildRunner.Frames(failure.StackTrace, context.Root).Select(f => f.Path).ToList();
                    if (places.Count == 0 || !File.Exists(places[places.Count - 1]) || changes.Any(c => PathUtil.Comparer.Equals(c.Target, places[places.Count - 1]))) continue;
                    var test = TextFile.Read(places[places.Count - 1]).Text;
                    var changed = changes.Where(c => c.Original is not null && File.Exists(c.Original) && c.Exists && IsCode(c.Target))
                        .Select(c => (File: c, Before: TextFile.Read(c.Original!).Text, Now: TextFile.Read(c.Target).Text)).ToList();
                    var used = changed.Where(c => places.Contains(c.File.Target, PathUtil.Comparer) || Names(c.File.Target, c.Before).Any(n => Regex.IsMatch(test, $@"\b{Regex.Escape(n)}\b"))).ToList();
                    var parts = (used.Count > 0 ? used : changed.Count == 1 ? changed : used).Select(c => (c.File, Lines: Gone(c.Before, c.Now))).Where(c => c.Lines.Count > 0).Take(MaxFiles).ToList();
                    if (parts.Count == 0) continue;
                    context.Stats.Count(AgentStats.TestTookOut);
                    return $"\n[note] This request did not change {context.Display(places[places.Count - 1])}. So unless {Short(failure.Name)} failed before, it fails because of what you changed. " +
                        string.Join(" ", parts.Select(p => $"Lines of {context.Display(p.File.Target)} that are gone since then:\n{string.Join("\n", p.Lines.Take(MaxLines).Select(l => "    " + l))}{(p.Lines.Count > MaxLines ? $"\n    ... and {p.Lines.Count - MaxLines} more" : "")}\n")) +
                        "Find the line whose effect the test needs, compare it with the one you wrote in its place, and put that effect back.";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Only a hint.
            }

            return null;
        }

        static bool IsCode(string path) => SyntaxChecker.IsCSharp(path) || XamlNames.IsXaml(path);

        /// <summary>What a test calls the file's code by.</summary>
        static IEnumerable<string> Names(string path, string text) =>
            XamlNames.IsXaml(path) ? new[] { Path.GetFileNameWithoutExtension(path) } : TypeName.Matches(text).Cast<Match>().Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal);

        /// <summary>The lines with code that the new text does not have anywhere, whatever their indentation.</summary>
        internal static IReadOnlyList<string> Gone(string before, string now)
        {
            var there = new HashSet<string>(TextFile.SplitLines(now).Select(l => l.Trim()), StringComparer.Ordinal);
            return TextFile.SplitLines(before).Select(l => l.Trim()).Where(l => l.Any(char.IsLetterOrDigit) && !l.StartsWith("//", StringComparison.Ordinal) && !l.StartsWith("using ", StringComparison.Ordinal) && !there.Contains(l))
                .Distinct(StringComparer.Ordinal).Select(l => l.Length > MaxLineLength ? l.Substring(0, MaxLineLength) + "..." : l).ToList();
        }

        static string Short(string name)
        {
            var parts = name.Split('(')[0].Split('.');
            return string.Join(".", parts.Skip(Math.Max(0, parts.Length - 2)));
        }
    }
}
