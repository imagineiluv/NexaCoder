using NexaCoder.Core.Files;
using Xunit;

namespace NexaCoder.Tests
{
    public class WorkflowGraphTests
    {
        static WorkflowGraph Read(string json) => new(json.Replace('\'', '"'));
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
