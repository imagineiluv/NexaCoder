using System;
using System.IO;
using NexaSwarmer.Core;
using Xunit;
namespace NexaSwarmer.Tests
{
    public sealed class EvidenceTests
    {
        [Theory]
        [InlineData("Passed", "1", "1", "0", "0", true)]
        [InlineData("Passed", "0", "0", "0", "0", false)]
        [InlineData("Passed", "2", "1", "0", "1", false)]
        [InlineData("Failed", "1", "0", "1", "0", false)]
        public void TrxRequiresActualNonemptyUnskippedResults(string outcome, string total, string passed, string failed, string skipped, bool expected)
        {
            string xml = $"<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><ResultSummary outcome='{outcome}'><Counters total='{total}' executed='{int.Parse(total)-int.Parse(skipped)}' passed='{passed}' failed='{failed}' notExecuted='{skipped}' /></ResultSummary></TestRun>";
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
            var result = TestEvidence.ReadTrx(input, 0);
            Assert.Equal(expected, result.Success);
        }
        [Fact]
        public void RecordedEvidenceMustMatchDigestAndOriginalPath()
        {
            var directory = Path.Combine(Path.GetTempPath(), "swarm-evidence-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "qa.trx");
                File.WriteAllText(path, "<TestRun><ResultSummary outcome='Passed'><Counters total='1' executed='1' passed='1' failed='0' notExecuted='0'/></ResultSummary></TestRun>");
                using var sha = System.Security.Cryptography.SHA256.Create();
                var recorded = new StageResult { Success = true, Tests = 1, ExitCode = 0, EvidencePath = path, EvidenceSha256 = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "").ToLowerInvariant() };
                Assert.True(TestEvidence.VerifyRecorded(recorded, path));
                Assert.False(TestEvidence.VerifyRecorded(recorded, Path.Combine(directory, "other.trx")));
                File.AppendAllText(path, " ");
                Assert.False(TestEvidence.VerifyRecorded(recorded, path));
            }
            finally { Directory.Delete(directory, true); }
        }
        [Fact]
        public void ProcessExitCannotBeIgnored()
        {
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<TestRun><ResultSummary outcome='Passed'><Counters total='1' executed='1' passed='1' failed='0' notExecuted='0'/></ResultSummary></TestRun>"));
            Assert.False(TestEvidence.ReadTrx(input, 1).Success);
        }
        [Fact]
        public void MalformedAndDtdRejected()
        {
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<!DOCTYPE TestRun [<!ENTITY x 'x'>]><TestRun>&x;</TestRun>"));
            Assert.False(TestEvidence.ReadTrx(input, 0).Success);
        }
    }
}
