using System;
using System.Linq;
using NexaSwarmer.Core;
using NexaSwarmer.Desktop;
using Xunit;
namespace NexaSwarmer.Tests
{
    public class DashboardProjectionTests
    {
        [Fact]
        public void ReleaseButtonNeedsApprovedExactCandidateAndBaseline()
        {
            var j = new Job { Stage=Stage.Approved, CandidateSha=new string('a',40), VerifiedSha=new string('a',40) };
            Assert.Null(DashboardProjection.ReleaseRequest(j));
            j.History.Add(new StageEvent { Stage=Stage.Plan, Result=new StageResult { Success=true, CandidateSha=new string('b',40) } });
            Assert.Equal(new string('b',40), DashboardProjection.ReleaseRequest(j)!.TargetSha);
            j.Lease="stale"; Assert.Null(DashboardProjection.ReleaseRequest(j));
            j.Lease=null; j.VerifiedSha=new string('c',40); Assert.Null(DashboardProjection.ReleaseRequest(j));
        }
        [Fact]
        public void ActiveAndQueuedAreDistinct()
        {
            var j = new Job { Stage = Stage.Develop };
            Assert.Equal("Queued", DashboardProjection.State(j));
            j.Lease = "lease";
            Assert.Equal("Running", DashboardProjection.State(j));
            j.Stage = Stage.Cancelled;
            Assert.Equal("Cancelling", DashboardProjection.State(j));
        }
        [Fact]
        public void UnknownMetricsAreNeverZero()
        {
            var j = new Job();
            Assert.Equal("Not reported", DashboardProjection.Tokens(j).Text);
            j.History.Add(new StageEvent { Result = new StageResult { PromptTokens=10, CompletionTokens=5 } });
            j.History.Add(new StageEvent { Result = new StageResult { PromptTokens=15, CompletionTokens=4 } });
            Assert.Equal("34", DashboardProjection.Tokens(j).Text);
            j.History.Add(new StageEvent { Result = new StageResult { RoleModel="local" } });
            Assert.Equal("34+", DashboardProjection.Tokens(j).Text);
        }
        [Fact]
        public void SearchCombinesStatusAndTerms()
        {
            var a = new Job { ProjectId="plant", Goal="test alarm", Stage=Stage.Develop, CandidateSha="abcdef" };
            a.Lease = "lease";
            Assert.True(DashboardProjection.Matches(a, "PLANT alarm", "Running"));
            Assert.False(DashboardProjection.Matches(a, "alarm", "Queued"));
            Assert.True(DashboardProjection.Matches(a, "abcdef", "All"));
        }
        [Fact]
        public void StaleQaAfterRepairIsNotComplete()
        {
            var j=new Job { Stage=Stage.Develop, Attempts=2, VerifiedSha=null };
            j.History.Add(new StageEvent { Stage=Stage.Test, Result=new StageResult { Success=true } });
            Assert.Equal("Recheck", DashboardProjection.StepState(j, Stage.Test));
            Assert.Equal("Repair queued", DashboardProjection.StepState(j, Stage.Develop));
        }
        [Fact]
        public void SnapshotRevisionIncludesLeaseAndFilter()
        {
            var j = new Job { Id="a" };
            var a = DashboardProjection.Revision(new[] {j}, "", "All");
            j.Lease="x";
            Assert.NotEqual(a, DashboardProjection.Revision(new[] {j}, "", "All"));
            Assert.NotEqual(a, DashboardProjection.Revision(new[] {j}, "a", "All"));
        }
    }
}