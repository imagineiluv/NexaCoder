using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Mcp
{
    // Data from a server is never authority. Phase 1 supports only bounded read/discover/preview/check.
    public sealed class McpAuthoringCatalog
    {
        public IReadOnlyList<McpAuthoringSkill> Skills { get; }
        McpAuthoringCatalog(IEnumerable<McpAuthoringSkill> skills) => Skills=Array.AsReadOnly(skills.ToArray());
        public static McpAuthoringCatalog Parse(string json,IReadOnlyList<McpToolInfo> listed)
        {
            var root=AuthoringValidation.Object(json,16384);
            if(AuthoringValidation.Text(root["schema"])!="nexa-authoring/2" || root["items"] is not JsonArray items || items.Count>32)
                throw new ArgumentException("Unsupported authoring catalog schema or size.");
            var skills=new List<McpAuthoringSkill>();
            var identities=new HashSet<string>(StringComparer.Ordinal);
            foreach(var token in items)
            {
                if(token is not JsonObject item)throw new ArgumentException("Skill descriptor must be an object.");
                string id=AuthoringValidation.Id(item["skillId"]),kind=AuthoringValidation.Id(item["artifactKind"]);
                string version=AuthoringValidation.Text(item["version"])??"";
                if(!Regex.IsMatch(version,@"\A[0-9]{1,4}(\.[0-9]{1,4}){1,3}\z"))throw new ArgumentException("Invalid skill version.");
                if(item["formats"] is not JsonArray fa || fa.Count<1 || fa.Count>16 ||
                    item["capabilities"] is not JsonArray ca || ca.Count<1 || ca.Count>32)
                    throw new ArgumentException("Invalid authoring format or capability count.");
                var formats=fa.Select(x=>AuthoringValidation.Format(x)).ToArray();
                if(formats.Distinct(StringComparer.Ordinal).Count()!=formats.Length ||
                    formats.Any(f=>!identities.Add(id+"\0"+version+"\0"+kind+"\0"+f)))
                    throw new ArgumentException("Duplicate skill identity.");
                var caps=new List<McpAuthoringCapability>();var keys=new HashSet<string>(StringComparer.Ordinal);
                foreach(var node in ca)
                {
                    if(node is not JsonObject cap)throw new ArgumentException("Capability must be an object.");
                    string key=AuthoringValidation.Id(cap["key"]),tool=AuthoringValidation.Id(cap["tool"]);
                    string operation=AuthoringValidation.Text(cap["operation"])??"";
                    if(!keys.Add(key) || operation is not ("read" or "discover" or "preview" or "check"))
                        throw new ArgumentException("Duplicate or unsupported capability operation.");
                    var candidates=listed.Where(t=>t.Name==tool).ToArray();
                    if(candidates.Length!=1 || !candidates[0].ReadOnlyHint || cap["requestSchema"] is not JsonObject schema ||
                        !JsonNode.DeepEquals(schema,candidates[0].InputSchema) || cap["receiptSchema"] is not JsonObject receipt)
                        throw new ArgumentException("Capability must match one actually listed read-only tool and exact schema.");
                    if(!AuthoringValidation.Bool(cap["requiresExactRevision"],out bool exact) ||
                        !AuthoringValidation.Bool(cap["requiresFreshConfirmation"],out bool fresh))
                        throw new ArgumentException("Explicit capability requirement flags are required.");
                    // Unsupported JSON Schema constraints must never silently become permissive.
                    AuthoringValidation.CheckSchema(schema,true,0);AuthoringValidation.CheckSchema(receipt,true,0);
                    caps.Add(new McpAuthoringCapability(key,tool,operation,schema,receipt,exact,fresh));
                }
                skills.Add(new McpAuthoringSkill(id,version,kind,formats,caps));
            }
            return new McpAuthoringCatalog(skills);
        }
    }
    public sealed class McpAuthoringSkill
    {
        public string SkillId{get;}
        public string Version{get;}
        public string ArtifactKind{get;}
        public IReadOnlyList<string> Formats{get;}
        public IReadOnlyList<McpAuthoringCapability> Capabilities{get;}
        internal McpAuthoringSkill(string id,string v,string kind,string[] formats,IEnumerable<McpAuthoringCapability> caps)
        {SkillId=id;Version=v;ArtifactKind=kind;Formats=Array.AsReadOnly(formats.ToArray());Capabilities=Array.AsReadOnly(caps.ToArray());}
    }
    public sealed class McpAuthoringCapability
    {
        public string Key{get;}
        public string Tool{get;}
        public string Operation{get;}
        public bool RequiresExactRevision{get;}
        public bool RequiresFreshConfirmation{get;}
        readonly JsonObject schema,receipt;
        internal McpAuthoringCapability(string key,string tool,string operation,JsonObject schema,JsonObject receipt,bool exact,bool fresh)
        {Key=key;Tool=tool;Operation=operation;this.schema=(JsonObject)schema.DeepClone();this.receipt=(JsonObject)receipt.DeepClone();RequiresExactRevision=exact;RequiresFreshConfirmation=fresh;}
        public bool Matches(McpToolInfo tool)=>tool.ReadOnlyHint && tool.Name==Tool && JsonNode.DeepEquals(schema,tool.InputSchema);
        public JsonObject RequestSchema=>(JsonObject)schema.DeepClone();
        public bool Accepts(JsonObject args)=>args.ToJsonString().Length<=65536 && AuthoringValidation.Valid(schema,args);
        public bool AcceptsReceipt(string json)
        {try{return AuthoringValidation.Valid(receipt,AuthoringValidation.Object(json,65536));}catch(ArgumentException){return false;}}
    }
    public sealed class McpArtifactRef
    {
        public string ProjectId{get;}
        public string ArtifactKind{get;}
        public string Format{get;}
        public string Source{get;}
        public string Revision{get;}
        public string? DraftId{get;}
        public McpArtifactRef(string projectId,string artifactKind,string format,string source,string revision,string? draftId=null)
        {
            ProjectId=AuthoringValidation.Id(projectId);ArtifactKind=AuthoringValidation.Id(artifactKind);Format=AuthoringValidation.Format(format);
            if(string.IsNullOrWhiteSpace(source)||source.Length>512||source.Any(c=>char.IsControl(c)||"\\:*?\"<>|".Contains(c)))
                throw new ArgumentException("Artifact source must be workspace-relative and canonical.");
            foreach(string part in source.Split('/'))
            {
                if(part.Length==0||part=="."||part==".."||part.EndsWith(".",StringComparison.Ordinal)||part.EndsWith(" ",StringComparison.Ordinal)
                    ||Regex.IsMatch(part,@"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
                    throw new ArgumentException("Invalid artifact path segment.");
            }
            if(revision==null||!Regex.IsMatch(revision,@"\A[a-f0-9]{64}\z"))throw new ArgumentException("Exact artifact digest required.");
            Source=source;Revision=revision;DraftId=draftId==null?null:AuthoringValidation.Id(draftId);
        }
    }
    public sealed class McpSelectionRef
    {
        public McpArtifactRef Artifact{get;}
        public IReadOnlyList<string> Elements{get;}
        public McpSelectionRef(McpArtifactRef artifact,IEnumerable<string> elements)
        {
            Artifact=artifact??throw new ArgumentNullException(nameof(artifact));
            var items=(elements??throw new ArgumentNullException(nameof(elements))).Take(257).Select(x=>AuthoringValidation.Id(x)).ToArray();
            if(items.Length<1||items.Length>256||items.Distinct(StringComparer.Ordinal).Count()!=items.Length)throw new ArgumentException("Invalid or duplicate element selection.");
            Elements=Array.AsReadOnly(items);
        }
    }

    internal static class AuthoringValidation
    {
        public static string? Text(JsonNode? node)=>node is JsonValue v&&v.TryGetValue<string>(out var s)?s:null;
        public static string Id(JsonNode? n)=>Id(Text(n));
        public static string Id(string? s)=>s!=null&&Regex.IsMatch(s,@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z")?s:throw new ArgumentException("Invalid authoring identifier.");
        public static string Format(JsonNode? n)=>Format(Text(n));
        public static string Format(string? s)=>s!=null&&Regex.IsMatch(s,@"\A[A-Za-z0-9][A-Za-z0-9_.+/-]{0,127}\z")?s:throw new ArgumentException("Invalid artifact format.");
        public static bool Bool(JsonNode? n,out bool flag){flag=false;return n is JsonValue v&&v.TryGetValue<bool>(out flag);}
        public static JsonObject Object(string json,int limit)
        {
            if(json==null||json.Length>limit)throw new ArgumentException("JSON exceeds authoring size limit.");
            try
            {
                using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=32});
                void Unique(JsonElement e)
                {
                    if(e.ValueKind==JsonValueKind.Object)
                    {
                        var keys=new HashSet<string>(StringComparer.Ordinal);
                        foreach(var p in e.EnumerateObject()){if(!keys.Add(p.Name))throw new ArgumentException("Duplicate JSON member.");Unique(p.Value);}
                    }
                    else if(e.ValueKind==JsonValueKind.Array)foreach(var x in e.EnumerateArray())Unique(x);
                }
                Unique(doc.RootElement);
                return JsonNode.Parse(json) as JsonObject??throw new ArgumentException("JSON object required.");
            }
            catch(JsonException e){throw new ArgumentException("Invalid bounded JSON.",e);}
        }
        // Deliberately small and exact schema subset for v2; unrecognized constraints are rejected.
        public static void CheckSchema(JsonObject schema,bool root,int depth)
        {
            if(depth>8)throw new ArgumentException("Authoring schema depth exceeded.");
            string type=Text(schema["type"])??"";
            if(root&&type!="object"||type is not ("object" or "array" or "string" or "boolean" or "integer" or "number"))
                throw new ArgumentException("Unsupported authoring schema type.");
            var allowed=new HashSet<string>(new[]{"type","description","title"},StringComparer.Ordinal);
            if(type=="object")
            {
                allowed.UnionWith(new[]{"properties","required","additionalProperties"});
                if(schema["properties"] is JsonObject props)
                {
                    if(props.Count>64)throw new ArgumentException("Too many schema properties.");
                    foreach(var p in props)if(p.Value is JsonObject child)CheckSchema(child,false,depth+1);else throw new ArgumentException("Invalid property schema.");
                }
                else if(schema.ContainsKey("properties"))throw new ArgumentException("Invalid properties.");
                if(schema.ContainsKey("required"))
                {
                    if(schema["required"] is not JsonArray r)throw new ArgumentException("Invalid required fields.");
                    var names=r.Select(Text).ToArray();
                    if(names.Any(n=>n==null||(schema["properties"] as JsonObject)?.ContainsKey(n)!=true)||names.Distinct(StringComparer.Ordinal).Count()!=names.Length)
                        throw new ArgumentException("Invalid required schema members.");
                }
                if(schema.ContainsKey("additionalProperties")&&!Bool(schema["additionalProperties"],out _))throw new ArgumentException("Unsupported additional properties schema.");
            }
            else if(type=="array")
            {
                allowed.Add("items");if(schema["items"] is not JsonObject item)throw new ArgumentException("Array item schema required.");CheckSchema(item,false,depth+1);
            }
            if(schema.Any(p=>!allowed.Contains(p.Key)))throw new ArgumentException("Unsupported authoring schema keyword.");
        }
        public static bool Valid(JsonObject schema,JsonNode? value)
        {
            if(value==null)return false;
            switch(Text(schema["type"]))
            {
                case "object":
                    if(value is not JsonObject obj)return false;
                    var props=schema["properties"] as JsonObject;
                    if(schema["required"] is JsonArray r&&r.Any(x=>!obj.ContainsKey(Text(x)!)))return false;
                    bool closed=Bool(schema["additionalProperties"],out bool additional)&&!additional;
                    return obj.All(p=>props?[p.Key] is JsonObject child?Valid(child,p.Value):!closed);
                case "array": return value is JsonArray a&&a.Count<=1000&&a.All(x=>Valid((JsonObject)schema["items"]!,x));
                case "string":return Text(value)!=null;
                case "boolean":return Bool(value,out _);
                case "integer":return value.GetValueKind()==JsonValueKind.Number&&long.TryParse(value.ToJsonString(),System.Globalization.NumberStyles.AllowLeadingSign,System.Globalization.CultureInfo.InvariantCulture,out _);
                case "number":return value.GetValueKind()==JsonValueKind.Number&&double.TryParse(value.ToJsonString(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out double d)&&!double.IsNaN(d)&&!double.IsInfinity(d);
                default:return false;
            }
        }
    }
}
