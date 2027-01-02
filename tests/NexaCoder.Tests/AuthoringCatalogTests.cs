using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using NexaCoder.Core.Mcp;
using Xunit;
namespace NexaCoder.Tests
{
    public sealed class AuthoringCatalogTests
    {
        static JsonObject Schema()=>new(){["type"]="object",["properties"]=new JsonObject{["json"]=new JsonObject{["type"]="string"}},["required"]=new JsonArray("json"),["additionalProperties"]=false};
        static McpToolInfo Tool(bool readOnly=true)=>new("owner_check",null,"check",Schema(),readOnly);
        static JsonObject Catalog(string tool="owner_check",string operation="check")=>new(){
            ["schema"]="nexa-authoring/2",["items"]=new JsonArray(new JsonObject{
                ["skillId"]="workflow",["version"]="1.0",["artifactKind"]="workflow",["formats"]=new JsonArray("native/1"),
                ["capabilities"]=new JsonArray(new JsonObject{["key"]="checkDraft",["tool"]=tool,["operation"]=operation,
                    ["requestSchema"]=Schema(),["receiptSchema"]=new JsonObject{["type"]="object"},["requiresExactRevision"]=true,["requiresFreshConfirmation"]=false})})};
        [Fact] public void BindsOnlyActualReadOnlyToolAndExactSchema()
        {
            var data=McpAuthoringCatalog.Parse(Catalog().ToJsonString(),new[]{Tool()});
            var x=Assert.Single(data.Skills);Assert.Equal("workflow",x.SkillId);
            var c=Assert.Single(x.Capabilities);Assert.Equal("owner_check",c.Tool);
            Assert.True(c.Accepts(new JsonObject{["json"]="{}"}));
            Assert.False(c.Accepts(new JsonObject{["json"]=1}));
            Assert.False(c.Accepts(new JsonObject{["json"]="{}",["unexpected"]=true}));
            Assert.False(c.Accepts(new JsonObject()));
            Assert.True(c.AcceptsReceipt("{}"));Assert.False(c.AcceptsReceipt("[]"));
        }
        [Fact] public void RejectsMissingToolAndMislabelledMutation()
        {
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(Catalog("fake").ToJsonString(),new[]{Tool()}));
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(Catalog().ToJsonString(),new[]{Tool(false)}));
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(Catalog(operation:"run").ToJsonString(),new[]{Tool()}));
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(Catalog().ToJsonString(),new[]{Tool(),Tool()}));
        }
        [Fact] public void RejectsChangedSchemaVersionDuplicateAndUnboundedCatalog()
        {
            var change=Catalog();change["items"]![0]!["capabilities"]![0]!["requestSchema"]!["required"]=new JsonArray();
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(change.ToJsonString(),new[]{Tool()}));
            var v=Catalog();v["schema"]="nexa-authoring/3";Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(v.ToJsonString(),new[]{Tool()}));
            var duplicate=Catalog();var items=(JsonArray)duplicate["items"]!;items.Add(items[0]!.DeepClone());
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(duplicate.ToJsonString(),new[]{Tool()}));
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse(new string(' ',16385),new[]{Tool()}));
            Assert.Throws<ArgumentException>(()=>McpAuthoringCatalog.Parse("{\"schema\":\"nexa-authoring/2\",\"schema\":\"nexa-authoring/2\",\"items\":[]}",new[]{Tool()}));
        }
        [Fact] public void AcceptsIntegerJsonValuesWithoutStringCoercion()
        {
            var data=Catalog();var schema=Schema();schema["properties"]!["round"]=new JsonObject{["type"]="integer"};
            data["items"]![0]!["capabilities"]![0]!["requestSchema"]=schema.DeepClone();
            var catalog=McpAuthoringCatalog.Parse(data.ToJsonString(),new[]{new McpToolInfo("owner_check",null,"check",schema,true)});
            var cap=Assert.Single(Assert.Single(catalog.Skills).Capabilities);
            Assert.True(cap.Accepts(new JsonObject{["json"]="{}",["round"]=2}));
            Assert.False(cap.Accepts(new JsonObject{["json"]="{}",["round"]="2"}));
            Assert.False(cap.Accepts(new JsonObject{["json"]="{}",["round"]=2.5}));
        }
        [Fact] public void ReceiptContractRejectsMissingRequiredAndWrongFieldTypes()
        {
            var data=Catalog();
            data["items"]![0]!["capabilities"]![0]!["receiptSchema"]=new JsonObject{
                ["type"]="object",["properties"]=new JsonObject{["valid"]=new JsonObject{["type"]="boolean"}},
                ["required"]=new JsonArray("valid")};
            var c=Assert.Single(Assert.Single(McpAuthoringCatalog.Parse(data.ToJsonString(),new[]{Tool()}).Skills).Capabilities);
            Assert.True(c.AcceptsReceipt("{\"valid\":false,\"diagnostic\":\"fixture\"}"));
            Assert.False(c.AcceptsReceipt("{\"unexpected\":true}"));
            Assert.False(c.AcceptsReceipt("{\"valid\":\"true\"}"));
        }
        [Theory]
        [InlineData("../escape")]
        [InlineData("C:\\unsafe")]
        [InlineData("/absolute")]
        [InlineData("folder/../escape")]
        [InlineData("folder//empty")]
        [InlineData("file:stream")]
        public void ArtifactReferencesRejectNonRelativeOrSpecialPaths(string path)
        {
            Assert.Throws<ArgumentException>(()=>new McpArtifactRef("local","workflow","native/1",path,new string('a',64)));
        }
        [Fact] public void SelectionBindsStableIdsAndExactArtifactRevision()
        {
            var artifact=new McpArtifactRef("local","workflow","native/1","src/model.workflow",new string('a',64));
            var s=new McpSelectionRef(artifact,new[]{"node-a","edge-b"});
            Assert.Equal(new string('a',64),s.Artifact.Revision);
            Assert.Throws<ArgumentException>(()=>new McpSelectionRef(artifact,new[]{"node-a","node-a"}));
            Assert.Throws<ArgumentException>(()=>new McpArtifactRef("local","workflow","native/1","src/model.workflow","latest"));
        }
    }
}
