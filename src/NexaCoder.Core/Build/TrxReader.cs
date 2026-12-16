using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace NexaCoder.Core.Build
{
    public sealed record TestCaseResult(string Name, string Outcome, string? Message, string? StackTrace, string? StdOut);

    public sealed class TestRunSummary
    {
        public int Total { get; set; }
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public List<TestCaseResult> Failures { get; } = new();

        /// <summary>Run-level messages such as "test host crashed" or "no test matches the filter".</summary>
        public List<string> RunMessages { get; } = new();

        public bool RunFailed { get; set; }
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
            var root = doc.Root;
            if (root is null) return;
            XNamespace ns = root.Name.Namespace;
            var results = root.Element(ns + "Results");
            if (results is not null)
            {
                foreach (var r in results.Elements(ns + "UnitTestResult"))
                {
                    var outcome = (string?)r.Attribute("outcome") ?? "";
                    summary.Total++;
                    if (outcome.Equals("Passed", StringComparison.OrdinalIgnoreCase))
                    {
                        summary.Passed++;
                        continue;
                    }

                    if (!FailedOutcomes.Contains(outcome, StringComparer.OrdinalIgnoreCase))
                    {
                        summary.Skipped++;
                        continue;
                    }

                    summary.Failed++;
                    var output = r.Element(ns + "Output");
                    var error = output?.Element(ns + "ErrorInfo");
                    var message = error?.Element(ns + "Message")?.Value;
                    var stack = error?.Element(ns + "StackTrace")?.Value;

                    // Data-driven tests put the failing row's details in InnerResults.
                    if (message is null && stack is null)
                    {
                        var inner = r.Descendants(ns + "ErrorInfo").FirstOrDefault();
                        message = inner?.Element(ns + "Message")?.Value;
                        stack = inner?.Element(ns + "StackTrace")?.Value;
                    }

                    summary.Failures.Add(new TestCaseResult(
                        (string?)r.Attribute("testName") ?? "?",
                        outcome,
                        message,
                        stack,
                        output?.Element(ns + "StdOut")?.Value));
                }
            }

            var resultSummary = root.Element(ns + "ResultSummary");
            if (resultSummary is null) return;
            var runOutcome = (string?)resultSummary.Attribute("outcome") ?? "";
            if (FailedOutcomes.Contains(runOutcome, StringComparer.OrdinalIgnoreCase)) summary.RunFailed = true;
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
