using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
namespace NexaSwarmer.Core
{
    public static class TestEvidence
    {
        // Trusted runner supplies exit code and fresh artifact from outside the checkout.
        public static StageResult ReadTrx(Stream input, int exitCode)
        {
            var result = new StageResult { ExitCode = exitCode, Detail = "Invalid or incomplete test evidence." };
            try
            {
                using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024 });
                var doc = XDocument.Load(reader);
                if (doc.Root == null || doc.Root.Name.LocalName != "TestRun") return result;
                var summary = doc.Root.Elements().SingleOrDefault(e => e.Name.LocalName == "ResultSummary");
                var counters = summary?.Elements().SingleOrDefault(e => e.Name.LocalName == "Counters");
                if (counters == null) return result;
                int Read(string key) => int.TryParse((string?)counters.Attribute(key), out var n) && n >= 0 ? n : -1;
                int total = Read("total"), executed = Read("executed"), passed = Read("passed"), failed = Read("failed"), skipped = Read("notExecuted");
                result.Tests = Math.Max(0, total); result.FailedTests = Math.Max(0, failed); result.SkippedTests = Math.Max(0, skipped);
                var outcome = (string?)summary!.Attribute("outcome");
                // Visual Studio's successful TRX may label the run Completed.
                result.Success = exitCode == 0 && total > 0 && executed == total && passed == total && failed == 0 && skipped == 0 &&
                    (outcome == "Passed" || outcome == "Completed");
                result.Detail = result.Success ? "All independently executed tests passed." : "Test gate failed (nonzero exit, missing, failed or skipped tests).";
                return result;
            }
            catch (Exception e) when (e is XmlException || e is InvalidOperationException || e is IOException)
            { return result; }
        }
    }
}
