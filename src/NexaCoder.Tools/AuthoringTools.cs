using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.Excel;

namespace NexaCoder.Tools
{
    public sealed class AuthoringDiscoverTool : ITool
    {
        readonly McpManager manager;
        public AuthoringDiscoverTool(McpManager manager)=>this.manager=manager;
        public string Name=>"authoring_discover";
        public string Description=>"Discover live, owner-declared read-only authoring skills by artifact kind and format. Choose an explicit server and capability; never executes a workflow.";
        public bool IsReadOnly=>true;
        public JsonObject Parameters{get;}=Schema.Object(("artifactKind",Schema.String("Owner artifact kind."),true),("format",Schema.String("Versioned input format."),true),("server",Schema.String("Optional exact owner server."),false));
        public string Summarize(ToolArgs args)=>"Discover owner authoring skills";
        public Task<ToolResult> ExecuteAsync(ToolArgs args,ToolContext context,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var matches=manager.FindAuthoringSkills(args.RequireString("artifactKind"),args.RequireString("format"),args.GetString("server"));
                var items=matches.Where(m=>m.Server.Options.Url==null&&m.Server.Options.BuiltIn!=null&&m.Server.IsConnected&&
                    context.Permissions.Evaluate(NexaCoder.Core.Permissions.PermissionEngine.McpStartAction,m.Server.Name)!=NexaCoder.Core.Permissions.PermissionEffect.Deny)
                    .Select(m=>new{server=m.Server.Name,skillId=m.Skill.SkillId,version=m.Skill.Version,artifactKind=m.Skill.ArtifactKind,formats=m.Skill.Formats,
                        capabilities=m.Skill.Capabilities.Select(c=>new{key=c.Key,operation=c.Operation,requestSchema=c.RequestSchema,requiresExactRevision=c.RequiresExactRevision,requiresFreshConfirmation=c.RequiresFreshConfirmation})}).ToArray();
                string json=JsonSerializer.Serialize(new{schema="nexa-authoring-discovery/1",items});
                return Task.FromResult(Encoding.UTF8.GetByteCount(json)>65536?ToolResult.Error("Authoring discovery exceeds output bound; select one owner."):ToolResult.Ok(json));
            }
            catch(ArgumentException){return Task.FromResult(ToolResult.Error("Invalid authoring selector."));}
        }
    }
    public sealed class AuthoringPreviewTool : ITool
    {
        readonly McpManager manager;
        public AuthoringPreviewTool(McpManager manager)=>this.manager=manager;
        public string Name=>"authoring_preview";
        public string Description=>"Preview an explicitly selected local owner's document-evidence capability. Read document-evidence first, cite fragment IDs through owner arguments. Source files are re-read locally at exact revisions. Never provide evidence yourself. No save/run.";
        public bool IsReadOnly=>true;
        public JsonObject Parameters{get;}=Schema.Object(("server",Schema.String("Exact local owner server."),true),("skillId",Schema.String("Discovered skill ID."),true),
            ("capability",Schema.String("Discovered preview key."),true),("artifactKind",Schema.String("Discovered artifact kind."),true),("format",Schema.String("Discovered format."),true),
            ("sources",new JsonObject{["type"]="array",["items"]=Schema.Object(("path",Schema.String("Workspace relative file."),true),("sourceRevision",Schema.String("Exact source SHA256 from read evidence."),true))},true),
            ("arguments",new JsonObject{["type"]="object",["description"]="Opaque owner-declared arguments; evidence is automatically injected and may not be supplied."},true));
        public string Summarize(ToolArgs args)=>"Review document with selected owner";
        public async Task<ToolResult> ExecuteAsync(ToolArgs args,ToolContext context,CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var matches=manager.FindAuthoringSkills(args.RequireString("artifactKind"),args.RequireString("format"),args.RequireString("server"))
                    .Where(m=>m.Skill.SkillId==args.RequireString("skillId")).ToArray();
                if(matches.Length!=1)return ToolResult.Error("Select one live owner skill; refresh discovery.");
                var owner=matches[0];
                var caps=owner.Skill.Capabilities.Where(c=>c.Key==args.RequireString("capability")&&c.Operation=="preview").ToArray();
                if(caps.Length!=1||!owner.Server.IsConnected||owner.Server.Options.Url!=null||owner.Server.Options.BuiltIn==null)return ToolResult.Error("Select one local read-only preview capability.");
                var cap=caps[0];var schema=cap.RequestSchema;
                if((string?)schema["properties"]?["evidence"]?["type"]!="string"||schema["required"] is not JsonArray required||!required.Any(x=>(string?)x=="evidence"))return ToolResult.Error("Owner does not declare an evidence input.");
                if(args.Raw["arguments"] is not JsonObject supplied||supplied.ContainsKey("evidence")||args.Raw["sources"] is not JsonArray sources||sources.Count is <1 or >8)
                    return ToolResult.Error("Provide 1-8 explicit sources and owner arguments without evidence override.");
                var outbound=(JsonObject)supplied.DeepClone();var evidence=new JsonArray();var captured=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach(var node in sources)
                {
                    token.ThrowIfCancellationRequested();if(node is not JsonObject source||source.Count!=2||source["path"] is not JsonValue p||!p.TryGetValue<string>(out string? relative)||
                        source["sourceRevision"] is not JsonValue r||!r.TryGetValue<string>(out string? revision)||revision.Length!=64||Path.IsPathRooted(relative))return ToolResult.Error("Invalid source identity.");
                    string full=context.ResolvePath(relative);
                    if(!PathUtil.IsUnder(context.Root,full)||!PathUtil.IsSafePath(full)||context.Refused(full)!=null||!captured.TryAdd(full,revision))return ToolResult.Error("Source is outside the approved workspace or duplicated.");
                    string? refused=await context.AuthorizeAsync("read",full,"Read selected evidence "+context.Display(full),null,token).ConfigureAwait(false);
                    if(refused!=null)return ToolResult.Error(refused);
                    if(new FileInfo(full).Length>context.Limits.MaxFileBytes)return ToolResult.Error("Document exceeds configured source size.");
                    var doc=DocumentEvidenceView.Capture(full,token,context.Limits.MaxFileBytes);if(doc.SourceSha256!=revision)return ToolResult.Error("Source revision changed; read evidence again.");
                    evidence.Add(DocumentEvidenceView.Envelope(doc));
                    if(Encoding.UTF8.GetByteCount(evidence.ToJsonString())>65536)return ToolResult.Error("Evidence exceeds one complete owner request. Select a smaller document set.");
                }
                outbound["evidence"]=evidence.ToJsonString();
                if(Encoding.UTF8.GetByteCount(outbound.ToJsonString())>65536)return ToolResult.Error("Owner request exceeds bounded envelope.");
                bool Current()
                {
                    foreach(var source in captured)
                    {
                        token.ThrowIfCancellationRequested();
                        if(!PathUtil.IsSafePath(source.Key)||context.Refused(source.Key)!=null)return false;
                        using var input=new FileStream(source.Key,FileMode.Open,FileAccess.Read,FileShare.Read);
                        if(input.Length>Math.Min(4*1024*1024,context.Limits.MaxFileBytes))return false;
                        using var sha=SHA256.Create();string digest=BitConverter.ToString(sha.ComputeHash(input)).Replace("-","").ToLowerInvariant();
                        if(digest!=source.Value)return false;
                    }
                    return true;
                }
                return await owner.Server.InvokeAuthoringAsync(cap,outbound,context,token,null,Current).ConfigureAwait(false);
            }
            catch(Exception e) when(e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {return ToolResult.Error("Document owner preview unavailable; review source and connection.");}
        }
    }
}
