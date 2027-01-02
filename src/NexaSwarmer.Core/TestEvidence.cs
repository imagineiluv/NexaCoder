using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
namespace NexaSwarmer.Core
{
    public static class TestEvidence
    {
        public static bool IsDigest(string? digest) => digest != null && Regex.IsMatch(digest, @"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant);

        public static bool VerifyRecorded(StageResult recorded, string expectedPath)
        {
            if (!recorded.Success || recorded.ExitCode != 0 || !IsDigest(recorded.EvidenceSha256) ||
                string.IsNullOrWhiteSpace(recorded.EvidencePath)) return false;
            try
            {
                var expected = Path.GetFullPath(expectedPath);
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!string.Equals(Path.GetFullPath(recorded.EvidencePath!), expected, comparison)) return false;
                // Refuse symlinks/junctions in the complete evidence path, including its containing directories.
                for (string? path = expected; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                using var stream = File.OpenRead(expected);
                if (stream.Length <= 0 || stream.Length > 64L * 1024 * 1024) return false;
                using var sha = SHA256.Create();
                var digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                if (!StringComparer.Ordinal.Equals(digest, recorded.EvidenceSha256)) return false;
                stream.Position = 0;
                var result = ReadTrx(stream, recorded.ExitCode.Value);
                return result.Success && result.Tests == recorded.Tests && result.FailedTests == recorded.FailedTests && result.SkippedTests == recorded.SkippedTests;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException || e is NotSupportedException) { return false; }
        }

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
