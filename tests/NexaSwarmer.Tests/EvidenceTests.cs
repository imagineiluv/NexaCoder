using System;
using System.IO;
using NexaSwarmer.Core;
using Xunit;
namespace NexaSwarmer.Tests
{
    public sealed class EvidenceTests
    {
        [Theory]
        [InlineData("Passed", "1", "1", "0", "0", false)]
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
        public void ActualRowsAreRequiredAndMustMatchSummary()
        {
            using var valid = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Trx("Passed")));
            Assert.True(TestEvidence.ReadTrx(valid, 0).Success);
            using var forged = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Trx("Passed").Replace("outcome='Passed'/>","outcome='Failed'/>")));
            Assert.False(TestEvidence.ReadTrx(forged, 0).Success);
        }
        static string Trx(string outcome) => "<TestRun><Results><UnitTestResult testId='11111111-1111-1111-1111-111111111111' executionId='22222222-2222-2222-2222-222222222222' testName='Check.Case' outcome='" + outcome + "'/></Results><TestDefinitions><UnitTest id='11111111-1111-1111-1111-111111111111' name='Check.Case'><Execution id='22222222-2222-2222-2222-222222222222'/><TestMethod adapterTypeName='executor://xunit' className='Check' name='Case'/></UnitTest></TestDefinitions><ResultSummary outcome='" + outcome + "'><Counters total='1' executed='1' passed='" + (outcome=="Passed"?"1":"0") + "' failed='" + (outcome=="Failed"?"1":"0") + "' notExecuted='0'/></ResultSummary></TestRun>";
        [Fact]
        public void RecordedEvidenceMustMatchDigestAndOriginalPath()
        {
            var directory = Path.Combine(Path.GetTempPath(), "swarm-evidence-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "qa.trx");
                File.WriteAllText(path, Trx("Passed"));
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
        public void LaneManifestRequiresEveryLaneAndExactBaselineIdentities()
        {
            var directory = Path.Combine(Path.GetTempPath(), "swarm-qa-manifest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                TestLane Lane(string tfm) => new TestLane { Project="Demo.csproj", TargetFramework=tfm,
                    Arguments=new System.Collections.Generic.List<string>{ "test","Demo.csproj","-f",tfm,"--logger","trx;LogFileName={trx}" } };
                var lanes = new[] { Lane("net8.0"), Lane("net48") };
                var m = new QaManifest { BaselineSha=new string('a',40), CandidateSha=new string('b',40) };
                Assert.False(TestEvidence.EvaluateManifest(m, lanes, directory).Success);
                for (int i=0;i<2;i++)
                {
                    var b=Path.Combine(directory,"qa-"+i+"-baseline.trx"); var c=Path.Combine(directory,"qa-"+i+"-candidate.trx");
                    File.WriteAllText(b,Trx("Failed")); File.WriteAllText(c,Trx("Passed"));
                    m.Lanes.Add(new QaLaneReceipt{Lane=lanes[i], BaselineExit=1,CandidateExit=0,BaselineHash=TestEvidence.HashFile(b),CandidateHash=TestEvidence.HashFile(c)});
                    Assert.Equal(i==1,TestEvidence.EvaluateManifest(m,lanes,directory).Success);
                }
                string mp=Path.Combine(directory,"qa-evidence.json");
                File.WriteAllText(mp,System.Text.Json.JsonSerializer.Serialize(m,JobStore.Json));
                var recorded=TestEvidence.EvaluateManifest(m,lanes,directory); recorded.EvidencePath=mp; recorded.EvidenceSha256=TestEvidence.HashFile(mp);
                Assert.True(TestEvidence.VerifyManifest(recorded,mp,lanes,m.BaselineSha));
                Assert.False(TestEvidence.VerifyManifest(recorded,mp,lanes,new string('c',40)));
                var changed=Path.Combine(directory,"qa-1-candidate.trx");
                File.WriteAllText(changed,Trx("Passed").Replace("11111111-1111-1111-1111-111111111111","33333333-3333-3333-3333-333333333333"));
                m.Lanes[1].CandidateHash=TestEvidence.HashFile(changed);
                Assert.False(TestEvidence.EvaluateManifest(m,lanes,directory).Success);
            }
            finally { Directory.Delete(directory,true); }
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
