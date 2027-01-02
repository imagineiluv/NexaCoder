using System;
using System.IO;
using System.Collections.Generic;
using System.Text.Json;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
namespace NexaSwarmer.Core
{
    public sealed class TestLane
    {
        public string Project { get; set; } = "";
        public string TargetFramework { get; set; } = "";
        public List<string> Arguments { get; set; } = new List<string>();
    }
    public sealed class QaLaneReceipt
    {
        public TestLane Lane { get; set; } = new TestLane();
        public string BaselineHash { get; set; } = "";
        public string CandidateHash { get; set; } = "";
        public int BaselineExit { get; set; }
        public int CandidateExit { get; set; }
    }
    public sealed class QaManifest
    {
        public string BaselineSha { get; set; } = "";
        public string CandidateSha { get; set; } = "";
        public List<QaLaneReceipt> Lanes { get; set; } = new List<QaLaneReceipt>();
    }
    public static class TestEvidence
    {
        public static void ValidateLanes(IReadOnlyList<TestLane> lanes)
        {
            if (lanes.Count == 0 || lanes.Count > 16) throw new ArgumentException("Configure 1 to 16 distinct QA lanes.");
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lane in lanes)
            {
                if (lane == null || !Regex.IsMatch(lane.Project ?? "", @"\A[A-Za-z0-9 _./\\-]+\.csproj\z") ||
                    Path.IsPathRooted(lane.Project) || lane.Project!.Replace('\\','/').Split('/').Any(p => p == "." || p == ".." || p == "") ||
                    !Regex.IsMatch(lane.TargetFramework ?? "", @"\Anet[A-Za-z0-9.-]+\z") ||
                    !keys.Add(lane.Project!.Replace('\\','/') + "|" + lane.TargetFramework))
                    throw new ArgumentException("Invalid or duplicate QA project/framework lane.");
                var a = lane.Arguments;
                if (a == null || a.Count != 6 || a[0] != "test" || a[1] != lane.Project || a[2] != "-f" || a[3] != lane.TargetFramework ||
                    a[4] != "--logger" || a[5] != "trx;LogFileName={trx}")
                    throw new ArgumentException("QA lane arguments must be: test <project> -f <framework> --logger trx;LogFileName={trx}.");
            }
        }
        public static IReadOnlyList<TestLane> ResolveLanes(ProjectProfile profile, string root)
        {
            if (!string.Equals(Path.GetFileNameWithoutExtension(profile.TestExecutable), "dotnet", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Only dotnet VSTest single-project lanes are supported.");
            if (profile.TestLanes != null) { ValidateLanes(profile.TestLanes); return profile.TestLanes; }
            var args = profile.TestArguments;
            if (args.Count != 4 || args[0] != "test" || args[2] != "--logger" || args[3] != "trx;LogFileName={trx}")
                throw new ArgumentException("Legacy QA requires one explicit single-target project; configure QA lanes otherwise.");
            var project = args[1];
            if (!Regex.IsMatch(project ?? "", @"\A[A-Za-z0-9 _./\\-]+\.csproj\z") || Path.IsPathRooted(project) ||
                project!.Replace('\\','/').Split('/').Any(p => p == "." || p == ".." || p == ""))
                throw new ArgumentException("Invalid legacy test project.");
            using var reader = XmlReader.Create(Path.Combine(root, project), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
            var doc = XDocument.Load(reader);
            var t = doc.Descendants().Where(e => e.Name.LocalName == "TargetFramework").ToArray();
            if (t.Length != 1 || doc.Descendants().Any(e => e.Name.LocalName == "TargetFrameworks") || t[0].Attribute("Condition") != null || t[0].Parent?.Attribute("Condition") != null)
                throw new ArgumentException("Legacy project must declare one literal unconditional TargetFramework or configure explicit QA lanes.");
            var lane = new TestLane { Project = project, TargetFramework = t[0].Value, Arguments = new List<string>{ "test", project, "-f", t[0].Value, "--logger", "trx;LogFileName={trx}" } };
            ValidateLanes(new[] { lane }); return new[] { lane };
        }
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

        public static string HashFile(string path)
        {
            for (string? p = Path.GetFullPath(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse path refused.");
            using var stream = File.OpenRead(path);
            if (stream.Length <= 0 || stream.Length > 64L * 1024 * 1024) throw new IOException("Invalid evidence length.");
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        public static StageResult EvaluateManifest(QaManifest manifest, IReadOnlyList<TestLane> expected, string directory)
        {
            var result = new StageResult { CandidateSha = manifest.CandidateSha, ExitCode = 1, Detail = "Invalid or incomplete lane evidence." };
            try
            {
                ValidateLanes(expected);
                if (!JobStore.IsCommit(manifest.BaselineSha) || !JobStore.IsCommit(manifest.CandidateSha) ||
                    manifest.Lanes.Count != expected.Count) return result;
                bool complete = true;
                for (int i = 0; i < expected.Count; i++)
                {
                    var lane = manifest.Lanes[i]; var want = expected[i];
                    if (lane.Lane.Project != want.Project || lane.Lane.TargetFramework != want.TargetFramework ||
                        !lane.Lane.Arguments.SequenceEqual(want.Arguments)) return result;
                    string baseline = Path.Combine(directory, "qa-" + i + "-baseline.trx");
                    string candidate = Path.Combine(directory, "qa-" + i + "-candidate.trx");
                    if (HashFile(baseline) != lane.BaselineHash || HashFile(candidate) != lane.CandidateHash) return result;
                    using var before = File.OpenRead(baseline);
                    using var after = File.OpenRead(candidate);
                    var b = ReadTrx(before, lane.BaselineExit); var c = ReadTrx(after, lane.CandidateExit);
                    result.Tests += c.Tests; result.FailedTests += c.FailedTests; result.SkippedTests += c.SkippedTests;
                    if (b.TestIdentities.Count == 0 || c.TestIdentities.Count == 0 || !b.TestIdentities.SequenceEqual(c.TestIdentities))
                    {
                        complete = false; result.FailureDetails.Add(want.Project + " / " + want.TargetFramework + ": baseline/candidate test identity mismatch or incomplete report.");
                    }
                    else if (!c.Success)
                    {
                        complete = false; result.FailureDetails.Add(want.Project + " / " + want.TargetFramework + ": " + c.Detail);
                    }
                }
                result.Success = complete && result.Tests > 0;
                result.ExitCode = result.Success ? 0 : 1;
                result.Detail = result.Success ? "All required test lanes passed with identical baseline test identities." :
                    string.Join("\n", result.FailureDetails).Substring(0, Math.Min(4000, string.Join("\n", result.FailureDetails).Length));
                return result;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is InvalidOperationException || e is UnauthorizedAccessException || e is NullReferenceException) { return result; }
        }
        public static bool VerifyManifest(StageResult recorded, string expectedPath, IReadOnlyList<TestLane> lanes, string? expectedBaseline)
        {
            if (!recorded.Success || recorded.ExitCode != 0 || recorded.EvidencePath != expectedPath || !IsDigest(recorded.EvidenceSha256)) return false;
            try
            {
                if (HashFile(expectedPath) != recorded.EvidenceSha256 || new FileInfo(expectedPath).Length > 1024 * 1024) return false;
                var manifest = JsonSerializer.Deserialize<QaManifest>(File.ReadAllText(expectedPath), JobStore.Json);
                if (manifest == null || !JobStore.IsCommit(expectedBaseline) || manifest.BaselineSha != expectedBaseline || manifest.CandidateSha != recorded.CandidateSha) return false;
                var result = EvaluateManifest(manifest, lanes, Path.GetDirectoryName(expectedPath)!);
                return result.Success && result.Tests == recorded.Tests && result.FailedTests == recorded.FailedTests && result.SkippedTests == recorded.SkippedTests;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is JsonException || e is UnauthorizedAccessException) { return false; }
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
                var rows = doc.Root.Elements().SingleOrDefault(e => e.Name.LocalName == "Results")?.Elements().ToArray();
                var definitions = doc.Root.Elements().SingleOrDefault(e => e.Name.LocalName == "TestDefinitions")?.Elements().ToArray();
                if (rows == null || definitions == null || total <= 0 || total != rows.Length || executed != total || skipped != 0 ||
                    definitions.Length != total || (long)passed + failed != total) return result;
                var identities = new HashSet<string>(StringComparer.Ordinal);
                var executions = new HashSet<Guid>();
                int passRows = 0, failRows = 0;
                foreach (var row in rows)
                {
                    if (row.Name.LocalName != "UnitTestResult" ||
                        !Guid.TryParse((string?)row.Attribute("testId"), out var id) ||
                        !Guid.TryParse((string?)row.Attribute("executionId"), out var execution) || !executions.Add(execution)) return result;
                    var def = definitions.SingleOrDefault(d => d.Name.LocalName == "UnitTest" &&
                        Guid.TryParse((string?)d.Attribute("id"), out var did) && did == id);
                    var method = def?.Elements().SingleOrDefault(e => e.Name.LocalName == "TestMethod");
                    var exe = def?.Elements().SingleOrDefault(e => e.Name.LocalName == "Execution");
                    if (method == null || !Guid.TryParse((string?)exe?.Attribute("id"), out var eid) || eid != execution) return result;
                    string[] fields = { (string?)method.Attribute("adapterTypeName") ?? "", (string?)method.Attribute("className") ?? "",
                        (string?)method.Attribute("name") ?? "", (string?)row.Attribute("testName") ?? "" };
                    if (fields.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 1024 || v.Any(char.IsControl))) return result;
                    string identity = id.ToString("D") + "\n" + string.Join("\n", fields);
                    if (!identities.Add(identity)) return result;
                    string? rowOutcome = (string?)row.Attribute("outcome");
                    if (rowOutcome == "Passed") passRows++;
                    else if (rowOutcome == "Failed")
                    {
                        failRows++;
                        if (result.FailureDetails.Count < 16)
                        {
                            var error = row.Elements().SingleOrDefault(e => e.Name.LocalName == "Output")?.Elements().SingleOrDefault(e => e.Name.LocalName == "ErrorInfo");
                            var stack = error?.Elements().SingleOrDefault(e => e.Name.LocalName == "StackTrace")?.Value ?? "";
                            // No exception messages, stdout or arbitrary paths are sent to model; only safe method identifiers and line numbers.
                            var location = Regex.Match(stack, @"\bline (\d{1,8})\b");
                            string name = fields[1] + "." + fields[2];
                            if (Regex.IsMatch(name, @"\A[A-Za-z0-9_.$+<>,`]+\z"))
                                result.FailureDetails.Add(name + (location.Success ? " (line " + location.Groups[1].Value + ")" : ""));
                        }
                    }
                    else return result;
                }
                if (passRows != passed || failRows != failed ||
                    counters.Attributes().Any(a => new[]{"error","timeout","aborted","inconclusive","passedButRunAborted","notRunnable","disconnected","warning","completed","inProgress","pending"}.Contains(a.Name.LocalName) && a.Value != "0")) return result;
                if ((failed == 0 && (exitCode != 0 || (outcome != "Passed" && outcome != "Completed"))) ||
                    (failed > 0 && (exitCode != 1 || outcome != "Failed"))) return result;
                result.TestIdentities = identities.OrderBy(x => x, StringComparer.Ordinal).ToList();
                result.Success = exitCode == 0 && total > 0 && executed == total && passed == total && failed == 0 && skipped == 0 &&
                    (outcome == "Passed" || outcome == "Completed");
                result.Detail = result.Success ? "All independently executed tests passed." : "Test gate failed: " + failed + " failed tests. " + string.Join("; ", result.FailureDetails);
                return result;
            }
            catch (Exception e) when (e is XmlException || e is InvalidOperationException || e is IOException)
            { return result; }
        }
    }
}
