using System;
using System.Linq;
using NexaSwarmer.Core;
using NexaSwarmer.Desktop;
using Xunit;
namespace NexaSwarmer.Tests
{
    public class V4UiProjectionTests
    {
        [Fact]
        public void GateDoesNotConfuseApprovalWithIntegration()
        {
            var j=new Job{Stage=Stage.Approved};
            Assert.Contains("not integrated",DashboardProjection.NextAction(j,true),StringComparison.OrdinalIgnoreCase);
            Assert.Contains("stale",DashboardProjection.NextAction(j,false),StringComparison.OrdinalIgnoreCase);
            j.Stage=Stage.AwaitingApproval; Assert.False(DashboardProjection.CanApprove(j,true));j.CandidateSha=j.VerifiedSha=new string('a',40);
            Assert.Contains("review evidence",DashboardProjection.NextAction(j,true),StringComparison.OrdinalIgnoreCase);
        }
        [Fact]
        public void TopologyGroupsIndependentNodesAndRejectsCycle()
        {
            var a=new WorkflowNodeDraft{Id="a",ProjectId="p",Goal="g"};
            var b=new WorkflowNodeDraft{Id="b",ProjectId="p",Goal="g"};
            var c=new WorkflowNodeDraft{Id="c",ProjectId="p",Goal="g"};
            c.Dependencies.Add(new WorkflowDependencyDraft{NodeId="a",Kind="requiresIntegratedCandidate"});
            c.Dependencies.Add(new WorkflowDependencyDraft{NodeId="b",Kind="orderOnly"});
            var levels=OperationsProjection.Topology(new[]{a,b,c});
            Assert.Equal(new[]{"a","b"},levels[0]);Assert.Equal(new[]{"c"},levels[1]);
            a.Dependencies.Add(new WorkflowDependencyDraft{NodeId="c",Kind="orderOnly"});
            Assert.Empty(OperationsProjection.Topology(new[]{a,b,c}));
        }
        [Fact]
        public void PlannerDraftCannotEscapeAllowlistOrConfigurationFence()
        {
            var draft=new ProposalDraftDto{Name="draft",ExpectedConfigRevision="revision",Nodes=new[]{new WorkflowNodeDraft{Id="a",ProjectId="p",Goal="g"}}};
            Assert.Null(OperationsProjection.ValidateProposal(draft,"revision",new[]{"p"}));
            Assert.NotNull(OperationsProjection.ValidateProposal(draft,"changed",new[]{"p"}));
            Assert.NotNull(OperationsProjection.ValidateProposal(draft,"revision",new[]{"other"}));
            draft.Nodes[0].Dependencies.Add(new WorkflowDependencyDraft{NodeId="a"});
            Assert.NotNull(OperationsProjection.ValidateProposal(draft,"revision",new[]{"p"}));
        }
        [Fact]
        public void PageQueryPreservesWhitespacesAndEncodesReservedCharacters()
        {
            Assert.Equal("jobs/page?offset=50&limit=50&compact=true&status=approval&boardSearch=a%20b%26c",DashboardProjection.PageQuery(50,"a b&c","Approval"));
        }
    }
}