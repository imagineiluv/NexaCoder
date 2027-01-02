using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaSwarmer.Core;
using Xunit;

namespace NexaSwarmer.Tests
{
    public sealed class WorkflowProposalTests
    {
        static readonly string Revision=new string('a',64);
        static WorkflowProposalRequest Request()=>new WorkflowProposalRequest {
            Name="review draft",Goal="Implement feature then tests",PlannerProjectId="alpha",
            AllowedProjectIds=new List<string>{"alpha","beta"},ExpectedConfigRevision=Revision
        };
        static Dictionary<string,ProposalProject> Projects()=>new Dictionary<string,ProposalProject>(StringComparer.Ordinal){
            ["alpha"]=new ProposalProject{Id="alpha",Revision=Revision,StandaloneKey="repo1",RequiresQaPlan=true},
            ["beta"]=new ProposalProject{Id="beta",Revision=Revision,StandaloneKey="repo2"}
        };
        static string Node(string id,string project,string deps="[]")=>"{\"id\":\""+id+"\",\"projectId\":\""+project+"\",\"goal\":\"Implement change\",\"dependencies\":"+deps+"}";
        static string Graph(params string[] nodes)=>"{\"nodes\":["+string.Join(",",nodes)+"]}";

        [Fact]
        public void SchemaAndPromptCarryOnlyAllowedProjectLabels()
        {
            var p=Projects();p["alpha"].StandaloneKey="PRIVATE_REPO_PATH";
            p["alpha"].ConfiguredModels=new Dictionary<Stage,string>{{Stage.Plan,"PRIVATE_MODEL_ID"}};
            var req=Request();
            string schema=WorkflowProposalParser.Schema(req.AllowedProjectIds).ToJsonString();
            Assert.Contains("alpha",schema);Assert.Contains("beta",schema);
            string prompt=WorkflowProposalParser.Prompt(req,p);
            Assert.DoesNotContain("PRIVATE_REPO_PATH",prompt);Assert.DoesNotContain("PRIVATE_MODEL_ID",prompt);
            Assert.DoesNotContain(Revision,prompt);
        }

        [Fact]
        public async Task TimeoutSealsStateBeforeUncooperativeCallEnds()
        {
            using var registry=new WorkflowProposalRegistry();
            var req=Request();req.TimeoutSeconds=5;
            var release=new TaskCompletionSource<SaveWorkflowTemplateRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var proposal=registry.Start(req,"model",ct=>release.Task);
            for(int i=0;i<100 && registry.Get(proposal.Id).State!="failed";i++)await Task.Delay(100);
            var failed=registry.Get(proposal.Id);
            Assert.Equal("failed",failed.State);Assert.Equal("timeout",failed.ErrorCode);Assert.True(registry.Busy);
            release.SetResult(new SaveWorkflowTemplateRequest{ExpectedConfigRevision=Revision});
            for(int i=0;i<100&&registry.Busy;i++)await Task.Delay(10);
            Assert.False(registry.Busy);Assert.Null(registry.Get(proposal.Id).Draft);
        }

        [Fact]
        public void ParsesStrictGraphWithPinnedProfilesAndNoTemplateIdentity()
        {
            var req=Request();var profiles=Projects();
            var draft=WorkflowProposalParser.Parse(Graph(Node("a","alpha"),Node("b","beta","[{\"nodeId\":\"a\",\"kind\":\"orderOnly\"}]")),req,profiles);
            Assert.Equal(Revision,draft.ExpectedConfigRevision);Assert.Equal("review draft",draft.Name);
            Assert.Null(draft.TemplateId);Assert.Null(draft.ExpectedRevision);Assert.Null(draft.Provenance);
            Assert.True(draft.Nodes[0].RequiresQaPlan);Assert.Equal(Revision,draft.Nodes[1].ProfileRevision);
        }

        [Theory]
        [InlineData("{\"nodes\":[],\"name\":\"extra\"}")]
        [InlineData("{\"nodes\":[],\"nodes\":[]}")]
        [InlineData("{\"nodes\":[{\"id\":\"a\",\"projectId\":\"alpha\",\"goal\":\"x\",\"dependencies\":[],\"profileRevision\":\"spoof\"}]}")]
        [InlineData("{\"nodes\":[{\"id\":\"a\",\"projectId\":\"outside\",\"goal\":\"x\",\"dependencies\":[]}]}")]
        [InlineData("Here is your plan: {\"nodes\": []}")]
        public void RejectsUnknownOrAmbiguousFields(string raw)
        { Assert.ThrowsAny<Exception>(()=>WorkflowProposalParser.Parse(raw,Request(),Projects())); }

        [Fact]
        public void RejectsCyclesAndCrossRepoIntegration()
        {
            var req=Request();var p=Projects();
            Assert.Throws<ArgumentException>(()=>WorkflowProposalParser.Parse(Graph(Node("a","alpha"),Node("b","beta","[{\"nodeId\":\"a\",\"kind\":\"requiresIntegratedCandidate\"}]")),req,p));
            Assert.Throws<ArgumentException>(()=>WorkflowProposalParser.Parse(Graph(Node("a","alpha","[{\"nodeId\":\"b\",\"kind\":\"orderOnly\"}]"),Node("b","beta","[{\"nodeId\":\"a\",\"kind\":\"orderOnly\"}]")),req,p));
            p["beta"].StandaloneKey="repo1";
            Assert.Equal(WorkflowDependencyKind.RequiresIntegratedCandidate,WorkflowProposalParser.Parse(Graph(Node("a","alpha"),Node("b","beta","[{\"nodeId\":\"a\",\"kind\":\"requiresIntegratedCandidate\"}]")),req,p).Nodes[1].Dependencies[0].Kind);
        }

        [Fact]
        public async Task CancelledLateModelResultCannotPublishAndActiveSlotIsHeld()
        {
            using var registry=new WorkflowProposalRegistry();
            var started=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource<SaveWorkflowTemplateRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var proposal=registry.Start(Request(),"model",async ct=>{started.SetResult(true);return await release.Task;});
            await started.Task;
            Assert.Throws<InvalidOperationException>(()=>registry.Start(Request(),"model",ct=>Task.FromResult(new SaveWorkflowTemplateRequest())));
            Assert.Equal("cancelled",registry.Cancel(proposal.Id).State);
            Assert.Throws<InvalidOperationException>(()=>registry.Start(Request(),"model",ct=>Task.FromResult(new SaveWorkflowTemplateRequest())));
            release.SetResult(new SaveWorkflowTemplateRequest{Name="late"});
            for(int i=0;i<100 && registry.Busy;i++) await Task.Delay(10);
            Assert.False(registry.Busy);Assert.Null(registry.Get(proposal.Id).Draft);
            Assert.Equal("cancelled",registry.Get(proposal.Id).State);
        }

        [Fact]
        public async Task SafeProposalIsCopyOnlyAndHasNoImplicitSave()
        {
            using var registry=new WorkflowProposalRegistry();
            var proposal=registry.Start(Request(),"model",ct=>Task.FromResult(WorkflowProposalParser.Parse(Graph(Node("a","alpha")),Request(),Projects())));
            for(int i=0;i<100 && registry.Busy;i++)await Task.Delay(10);
            var ready=registry.Get(proposal.Id);Assert.Equal("ready",ready.State);
            ready.Draft!.Nodes.Clear();
            Assert.Single(registry.Get(proposal.Id).Draft!.Nodes);
        }
    }
}
