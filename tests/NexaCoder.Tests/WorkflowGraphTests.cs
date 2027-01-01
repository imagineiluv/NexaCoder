using System.Linq;
using NexaCoder.Core.Files;
using Xunit;

namespace NexaCoder.Tests
{
    public class WorkflowGraphTests
    {
        [Fact]
        public void LocalDeviceEditsAreAtomicAndPreserveOtherLinksAndMetadata()
        {
            var original=Read("{'schema':'nexa-scenario/0.1','links':["+
                "{'id':'L','client':'a','server':'b','address':'127.0.0.1:9000','kind':'tcp','extension':123},"+
                "{'id':'R','address':'192.0.2.1:9000','kind':'tcp'},{'id':'M','address':{'test':'127.0.0.1:1'},'kind':'tcp'}],"+
                "'scenarios':[{'id':'s','steps':[{'t':0,'at':'a'}]}]}");
            var link=Assert.Single(original.LocalDevices());
            var edited=link with { Client="b",Server="a",Protocol="hsms",Port=5000 };
            var next=original.ConfigureDevices(new[]{edited});
            Assert.Equal(edited,Assert.Single(next.LocalDevices()));
            Assert.Contains("192.0.2.1:9000",next.Text);
            Assert.Contains("127.0.0.1:1",next.Text);
            Assert.Contains("123",next.Text);
            Assert.Same(original,original.ConfigureDevices(new[]{link}));
            foreach (var invalid in new[]{edited with {Port=0},edited with {Port=65536},edited with {Protocol="mqtt"},
                edited with {Client="x"},edited with {Index=1}})
                Assert.Throws<System.InvalidOperationException>(()=>original.ConfigureDevices(new[]{invalid}));
            Assert.Throws<System.InvalidOperationException>(()=>original.ConfigureDevices(new[]{edited,edited}));
            Assert.Equal(link,Assert.Single(original.LocalDevices()));
        }

        [Theory]
        [InlineData("{'1':{'ms':80}}",true)]
        [InlineData("{'1':{'ms':'80'}}",false)]
        [InlineData("{'2':{'ms':80}}",false)]
        [InlineData("{'1':{'workflow':'elsewhere'}}",false)]
        public async System.Threading.Tasks.Task PlcDiagnosisScopesScalarChanges(string patch,bool valid)
        {
            var graph=Read(Graph.Replace("'typeId':'delay'","'typeId':'delay','properties':{'ms':12}"));
            var llm=new ScriptedLlm().ThenAnswer(("{'cause':'delay','evidence':'trace','fix':'adjust','retest':'repeat','changes':"+patch+"}").Replace((char)39,'"'));
            var task=new GraphRevision(graph,new[]{0}).DiagnoseAsync(llm,"PLC fault","",default);
            if (!valid) await Assert.ThrowsAsync<System.IO.InvalidDataException>(()=>task);
            else
            {
                var result=await task;
                Assert.Contains("80",result.Proposal!.Nodes[0].Json);
                Assert.Contains("12",graph.Nodes[0].Json);
                Assert.Equal(graph.Nodes[1].Json,result.Proposal.Nodes[1].Json);
            }
        }

        static WorkflowGraph Read(string json) => new(json.Replace('\'', '"'));
        [Theory]
        [InlineData("{}",false)]
        [InlineData("{'1':1}",true)]
        [InlineData("{'2':1}",null)]
        [InlineData("{'1':-1}",null)]
        [InlineData("{'1':{'expect':'anything'}}",null)]
        public async System.Threading.Tasks.Task FailureDiagnosisPreservesChecksAndScope(string times,bool? changed)
        {
            var graph = Read("{'schema':'nexa-scenario/0.1','scenarios':[{'id':'s','steps':[{'t':0,'at':'a','expect':'ACK'},{'t':2,'at':'private'}]}]}");
            var revision = new GraphRevision(graph,new[]{0});
            var llm = new ScriptedLlm().ThenAnswer(("{'cause':'delay','evidence':'late','fix':'adjust','retest':'repeat','times':"+times+"}").Replace('\'','"'));
            var task = revision.DiagnoseAsync(llm,"watch sample","",default);
            if (!changed.HasValue)
                await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => task);
            else
            {
                var answer = await task;
                Assert.Contains("delay",answer.Analysis);
                Assert.Equal(changed.Value,answer.Proposal != null);
                if (answer.Proposal != null)
                {
                    Assert.Contains("ACK",answer.Proposal.Nodes[0].Json);
                    Assert.Equal(graph.Nodes[1],answer.Proposal.Nodes[1]);
                }
            }
            var prompt = llm.Requests.Single().Messages.Last().Content;
            Assert.Contains("watch sample",prompt);
            Assert.DoesNotContain("private",prompt);
        }
        [Theory]
        [InlineData("Ready",true)]
        [InlineData("",true)]
        [InlineData("Missing",false)]
        [InlineData("Busy",false)]
        public async System.Threading.Tasks.Task TagSuggestionUsesOnlyEligibleNames(string name,bool allowed)
        {
            var graph = Read("{'schema':'nexa-scenario/0.1','signals':{'Ready':'M100','Busy':'M101'},'scenarios':[{'id':'test','steps':[{'t':1,'at':'private','see':{'on':['Redy'],'off':['Busy']}}]}]}");
            var revision = new GraphRevision(graph,new[]{0});
            var item = graph.MissingTags(0).Single();
            var llm = new ScriptedLlm().ThenAnswer(("{'name':'"+name+"','reason':'similar'}").Replace('\'','"'));
            var answer = revision.SuggestTagAsync(llm,item,default);
            if (allowed) Assert.Equal(name,(await answer).Name);
            else await Assert.ThrowsAsync<System.InvalidOperationException>(() => answer);
            var payload = llm.Requests.Single().Messages.Last().Content;
            Assert.Equal(revision.TagPreview(item),payload);
            Assert.Contains("Ready",payload);
            foreach (var excluded in new[]{"Busy","private","M100","M101"}) Assert.DoesNotContain(excluded,payload);
        }
        [Fact]
        public void RepairsOnlyUnknownReferencesAndPreservesCheckPolarity()
        {
            var graph = Read("{'schema':'nexa-scenario/0.1','signals':{'Ready':'M1','Busy':'M2'},'scenarios':[{'id':'line','steps':[{'t':0,'from':'a','to':'b','sig':'Redy','on':false},{'t':1,'at':'a','see':{'off':['Busy'],'on':['Readyy']}}]}]}");
            Assert.Equal(2,graph.Errors.Count);
            var missing = graph.MissingTags(0).Single();
            Assert.Throws<System.InvalidOperationException>(() => graph.RepairTag(0,missing,"new"));
            var draft = graph.Edit(false,0,graph.RepairTag(0,missing,"Ready"));
            Assert.Contains("false",draft.Nodes[0].Json);
            Assert.Throws<System.InvalidOperationException>(() => draft.RepairTag(0,missing,"Busy"));
            var sight = draft.MissingTags(1).Single();
            Assert.Throws<System.InvalidOperationException>(() => draft.RepairTag(1,sight,"Busy"));
            var result = draft.Edit(false,1,draft.RepairTag(1,sight,"Ready"));
            Assert.Empty(result.Errors);
            Assert.Contains("Busy",result.Nodes[1].Json);
            Assert.Contains("Redy",graph.Nodes[0].Json);
        }
        [Fact]
        public async System.Threading.Tasks.Task RepairsInvalidProposalWithoutSharingUnselectedData()
        {
            var graph = Read(Graph);
            var llm = new ScriptedLlm().ThenAnswer("{}").ThenAnswer(
                "{'1':{'id':'a','typeId':'delay','ports':[{'id':'out','direction':'output'}],'properties':{'ms':80}}}".Replace('\'','"'));
            var result = await new GraphRevision(graph,new[]{0}).SuggestAsync(llm,"Delay 80ms",default);
            Assert.Equal(2,llm.Requests.Count);
            foreach (var request in llm.Requests)
            {
                Assert.DoesNotContain("opaque",request.Messages.Last().Content);
                Assert.DoesNotContain("end",request.Messages.Last().Content);
            }
            Assert.Contains("80",result.Nodes[0].Json);
            Assert.Equal(graph.Nodes[1],result.Nodes[1]);
            Assert.Equal(graph.Edges[0],result.Edges[0]);
        }

        [Fact]
        public async System.Threading.Tasks.Task OutOfScopeResponseRejectedAfterOneRetry()
        {
            var graph = Read(Graph);
            var llm = new ScriptedLlm().ThenAnswer("{\"2\":{}}").ThenAnswer("{\"1\":{\"id\":\"b\"}}");
            await Assert.ThrowsAsync<System.IO.InvalidDataException>(() =>
                new GraphRevision(graph,new[]{0}).SuggestAsync(llm,"change",default));
            Assert.Equal("a",graph.Nodes[0].Id);
            Assert.Equal(2,llm.Requests.Count);
        }

        [Fact]
        public async System.Threading.Tasks.Task SelectedStepsAreValidatedTogetherAndKeepTheirPositions()
        {
            var graph = Read(@"{'schema':'nexa-scenario/0.1','scenarios':[{'id':'first','steps':[
                {'t':0,'at':'a'},{'t':1,'at':'private'},{'t':2,'at':'b'}]}]}");
            var edit = new GraphRevision(graph,new[]{2,0});
            var llm = new ScriptedLlm()
                .ThenAnswer("{'1':{'t':0,'at':'a'},'3':{'t':-1,'at':'b'}}".Replace('\'','"'))
                .ThenAnswer("{'3':{'t':3,'at':'b'},'1':{'t':0.5,'at':'a'}}".Replace('\'','"'));
            var changed = await edit.SuggestAsync(llm,"adjust timing",default);
            Assert.Empty(changed.Errors);
            Assert.Contains("0.5",changed.Nodes[0].Json);
            Assert.Equal(graph.Nodes[1],changed.Nodes[1]);
            Assert.Contains("3",changed.Nodes[2].Json);
            Assert.DoesNotContain("private",edit.Preview(changed));
            Assert.All(llm.Requests,r => Assert.DoesNotContain("private",r.Messages.Last().Content));
        }

        [Fact]
        public async System.Threading.Tasks.Task CancellationBeforeGenerationSendsNothing()
        {
            var llm = new ScriptedLlm();
            var edit = new GraphRevision(Read(Graph),new[]{0});
            await Assert.ThrowsAnyAsync<System.OperationCanceledException>(() =>
                edit.SuggestAsync(llm,"change",new System.Threading.CancellationToken(true)));
            Assert.Empty(llm.Requests);
        }

        const string Graph = @"{'metadata':{'opaque':42},'graph':{'nodes':[
            {'id':'a','typeId':'delay','ports':[{'id':'out','direction':'output'}]},
            {'id':'b','typeId':'end','ports':[{'id':'in','direction':'input'}]}],
            'edges':[{'id':'e','from':{'nodeId':'a','portId':'out'},'to':{'nodeId':'b','portId':'in'}}]},
            'editor':{'nodes':{'a':{'label':'remove me'}},'edges':{'e':{'label':'remove me'}}}}";

        [Fact]
        public void DeleteCascadesWithoutMutatingSnapshot()
        {
            var graph = Read(Graph);
            Assert.Empty(graph.Errors);
            var after = graph.Edit(false,0,null);
            Assert.Single(after.Nodes);
            Assert.Empty(after.Edges);
            Assert.Contains("opaque",after.Text);
            Assert.DoesNotContain("remove me",after.Text);
            Assert.Single(graph.Edges);
        }

        [Fact]
        public void WrongDirectionAndUnknownNodeAreReported()
        {
            Assert.Single(Read(Graph.Replace("output","input")).Errors);
            Assert.Single(Read(Graph.Replace("'nodeId':'b'","'nodeId':'missing'")).Errors);
        }

        [Fact]
        public void EditingSecondSequencePreservesFirst()
        {
            var graph = Read("{'schema':'nexa-scenario/0.1','scenarios':[{'id':'a','steps':[]},{'id':'b','steps':[{'t':0}]}]}");
            var after = new WorkflowGraph(graph.Text,1).Edit(false,-1,"{\"t\":1}");
            Assert.Single(after.Edges);
            Assert.Empty(new WorkflowGraph(after.Text).Nodes);
            Assert.Throws<System.InvalidOperationException>(() => after.Edit(true,0,null));
        }
    }
}
