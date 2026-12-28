using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NexaCoder.Core.Build
{
    public sealed record TestCaseResult(string Name, string Outcome, string? Message, string? StackTrace, string? StdOut)
    {
        // VSTest testId is a run-specific lookup key, not a cross-run identity.
        public string? FullName { get; init; }
        public string? Source { get; init; }
        public string? DataRow { get; init; }

        public string MethodName => FullName ?? Name.Split('(')[0].Trim();

        public bool SameCase(TestCaseResult other) =>
            string.Equals(MethodName, other.MethodName, StringComparison.Ordinal) &&
            string.Equals(Name, other.Name, StringComparison.Ordinal) &&
            string.Equals(Source, other.Source, Files.PathUtil.Comparison) &&
            string.Equals(DataRow, other.DataRow, StringComparison.Ordinal);

        public bool IsPassed => string.Equals(Outcome, "Passed", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class TestRunSummary
    {
        public int Total { get; set; }
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public List<TestCaseResult> Failures { get; } = new();

        /// <summary>Observed case rows, including passed and skipped. Unambiguous matching is required for a reproduced bug.</summary>
        public List<TestCaseResult> Cases { get; } = new();

        /// <summary>Hashes of expected test assemblies observed at receipt collection, keyed by normalized absolute path.</summary>
        public Dictionary<string, string> AssemblyHashes { get; } = new(Files.PathUtil.Comparer);
        public Dictionary<string, string> DebugSymbolHashes { get; } = new(Files.PathUtil.Comparer);

        public bool ProvesPassed(TestCaseResult expected)
        {
            var matches = Cases.Where(c => c.SameCase(expected)).ToList();
            // A display name alone does not prove which test assembly/project executed it.
            return !RunFailed && !string.IsNullOrWhiteSpace(expected.Source) && matches.Count == 1 && matches[0].IsPassed;
        }

        /// <summary>Run-level messages such as "test host crashed" or "no test matches the filter".</summary>
        public List<string> RunMessages { get; } = new();

        public bool RunFailed { get; set; }

        // Keep legacy RunFailed semantics. A separate receipt distinguishes a fully executed,
        // ordinary assertion-failure run from a crashed or incomplete test host.
        internal bool ParsedCaseFailure { get; set; }
        internal bool ParsedIncompleteRun { get; set; }
        public bool CaseFailuresOnly => RunFailed && ParsedCaseFailure && !ParsedIncompleteRun;
    }

    /// <summary>
    /// Reads Visual Studio test result files (.trx), which dotnet test and vstest.console write with "--logger trx".
    /// The file format is the same for MSTest, NUnit and xUnit and does not depend on the console language.
    /// </summary>
    public static class TrxReader
    {
        static readonly string[] FailedOutcomes = { "Failed", "Error", "Timeout", "Aborted" };

        public static TestRunSummary Read(IEnumerable<string> files)
        {
            var summary = new TestRunSummary();
            foreach (var file in files) Merge(summary, XDocument.Load(file));
            return summary;
        }

        public static TestRunSummary Parse(string xml)
        {
            var summary = new TestRunSummary();
            Merge(summary, XDocument.Parse(xml));
            return summary;
        }

        static void Merge(TestRunSummary summary, XDocument doc)
        {
            int firstCase = summary.Cases.Count;
            var root = doc.Root;
            if (root is null) { summary.ParsedIncompleteRun = true; return; }
            XNamespace ns = root.Name.Namespace;
            var results = root.Element(ns + "Results");
            if (results is not null)
            {
                var definitions = root.Element(ns + "TestDefinitions")?.Elements(ns + "UnitTest")
                    .Where(t => t.Attribute("id") is not null)
                    .GroupBy(t => (string)t.Attribute("id")!, StringComparer.Ordinal)
                    .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal)
                    ?? new Dictionary<string, XElement>(StringComparer.Ordinal);
                foreach (var parent in results.Elements(ns + "UnitTestResult"))
                {
                    // Data-driven result containers are not individual completed test cases.
                    var rows = parent.Descendants(ns + "UnitTestResult")
                        .Where(r => !r.Descendants(ns + "UnitTestResult").Any()).ToList();
                    if (rows.Count == 0) rows.Add(parent);
                    foreach (var r in rows)
                    {
                        var outcome = (string?)r.Attribute("outcome") ?? "";
                        string name = (string?)r.Attribute("testName") ?? "?";
                        var id = (string?)r.Attribute("testId") ?? (string?)parent.Attribute("testId") ?? "";
                        definitions.TryGetValue(id, out var definition);
                        var method = definition?.Element(ns + "TestMethod");
                        string? cls = (string?)method?.Attribute("className");
                        string? methodName = (string?)method?.Attribute("name");
                        var output = r.Element(ns + "Output");
                        var error = output?.Element(ns + "ErrorInfo") ?? r.Descendants(ns + "ErrorInfo").FirstOrDefault();
                        var item = new TestCaseResult(name, outcome, error?.Element(ns + "Message")?.Value,
                            error?.Element(ns + "StackTrace")?.Value, output?.Element(ns + "StdOut")?.Value)
                        {
                            FullName = cls is { Length: > 0 } && methodName is { Length: > 0 } ? cls + "." + methodName : null,
                            Source = (string?)method?.Attribute("codeBase") ?? (string?)definition?.Attribute("storage"),
                            DataRow = (string?)r.Attribute("dataRowInfo"),
                        };
                        summary.Cases.Add(item);
                        summary.Total++;
                        if (item.IsPassed) summary.Passed++;
                        else if (!FailedOutcomes.Contains(outcome, StringComparer.OrdinalIgnoreCase)) summary.Skipped++;
                        else
                        {
                            summary.Failed++;
                            summary.Failures.Add(item);
                        }
                    }
                }
            }

            var resultSummary = root.Element(ns + "ResultSummary");
            if (resultSummary is null) { summary.ParsedIncompleteRun = true; return; }
            var runOutcome = (string?)resultSummary.Attribute("outcome") ?? "";
            if (FailedOutcomes.Contains(runOutcome, StringComparer.OrdinalIgnoreCase)) summary.RunFailed = true;
            var rowsInFile = summary.Cases.Skip(firstCase).ToList();
            int passedInFile = rowsInFile.Count(c => c.IsPassed);
            int failedInFile = rowsInFile.Count(c => string.Equals(c.Outcome, "Failed", StringComparison.OrdinalIgnoreCase));
            var counters = resultSummary.Element(ns + "Counters");
            bool CountMatches(string field, int expected) =>
                int.TryParse((string?)counters?.Attribute(field), out int actual) && actual == expected;
            bool cleanEvents = resultSummary.Descendants(ns + "RunInfo").All(i =>
            {
                var outcome = (string?)i.Attribute("outcome") ?? "";
                // xUnit VSTest reports each ordinary failing case as a RunInfo Error.
                // Accept only the exact adapter diagnostic for an actual failed row.
                var text = i.Element(ns + "Text")?.Value.Trim() ?? "";
                var xunit = Regex.Match(text, @"^\[xUnit\.net \d{2,}:\d{2}:\d{2}\.\d{2,}\]\s+(.+) \[FAIL\]$");
                bool caseDiagnostic = outcome.Equals("Error", StringComparison.OrdinalIgnoreCase) && xunit.Success &&
                    rowsInFile.Any(c => c.Outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase) &&
                        c.Name == xunit.Groups[1].Value);
                return caseDiagnostic || outcome.Equals("Warning", StringComparison.OrdinalIgnoreCase) ||
                    outcome.Equals("Informational", StringComparison.OrdinalIgnoreCase) || outcome.Equals("Info", StringComparison.OrdinalIgnoreCase);
            });
            bool cleanCounters = counters is not null && CountMatches("total", rowsInFile.Count) && CountMatches("executed", rowsInFile.Count) &&
                CountMatches("passed", passedInFile) && CountMatches("failed", failedInFile) &&
                new[] { "error", "timeout", "aborted", "notRunnable", "disconnected", "passedButRunAborted", "inconclusive", "inProgress", "pending" }
                    .All(field => counters.Attribute(field) is null || CountMatches(field, 0));
            bool complete = rowsInFile.Count > 0 && passedInFile + failedInFile == rowsInFile.Count && cleanEvents && cleanCounters;
            bool ordinaryFailure = string.Equals(runOutcome, "Failed", StringComparison.OrdinalIgnoreCase) && failedInFile > 0;
            bool ordinaryPass = (string.Equals(runOutcome, "Passed", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(runOutcome, "Completed", StringComparison.OrdinalIgnoreCase)) && failedInFile == 0;
            if (!complete || !ordinaryFailure && !ordinaryPass) summary.ParsedIncompleteRun = true;
            if (complete && ordinaryFailure) summary.ParsedCaseFailure = true;
            foreach (var text in resultSummary.Descendants(ns + "RunInfo").Select(i => i.Element(ns + "Text")?.Value))
            {
                if (text is { Length: > 0 } && summary.RunMessages.Count < 5) summary.RunMessages.Add(text.Trim());
            }
        }

        public static IReadOnlyList<string> FindFiles(string directory)
        {
            if (!Directory.Exists(directory)) return Array.Empty<string>();
            return Directory.GetFiles(directory, "*.trx", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        }

        public static TestRunSummary? TryRead(string directory, out string? problem)
        {
            problem = null;
            var files = FindFiles(directory);
            if (files.Count == 0) return null;
            try
            {
                return Read(files);
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                problem = $"Could not read the test results ({ex.Message}).";
                return null;
            }
        }
    }
}
