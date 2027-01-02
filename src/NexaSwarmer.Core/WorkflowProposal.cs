using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NexaSwarmer.Core
{
    public sealed class WorkflowProposalRequest
    {
        public string Name { get; set; } = "";
        public string Goal { get; set; } = "";
        public string PlannerProjectId { get; set; } = "";
        public List<string> AllowedProjectIds { get; set; } = new List<string>();
        public string ExpectedConfigRevision { get; set; } = "";
        public int TimeoutSeconds { get; set; } = 60;
        internal static bool Id(string? id) => id!=null && Regex.IsMatch(id,@"\A[A-Za-z0-9_-]{1,64}\z",RegexOptions.CultureInvariant);
        internal static bool Text(string? value,int max) => !string.IsNullOrWhiteSpace(value) && value!.Length<=max &&
            !value.Any(c=>char.IsControl(c) && c!='\r' && c!='\n' && c!='\t');
        public void Validate()
        {
            if(!Text(Name,128) || Name.Any(char.IsControl) || !Text(Goal,8000) || !Id(PlannerProjectId) ||
                AllowedProjectIds==null || AllowedProjectIds.Count<1 || AllowedProjectIds.Count>32 ||
                AllowedProjectIds.Any(x=>!Id(x)) || AllowedProjectIds.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=AllowedProjectIds.Count ||
                !TestEvidence.IsDigest(ExpectedConfigRevision) || TimeoutSeconds<5 || TimeoutSeconds>120)
                throw new ArgumentException("Invalid proposal request, revision or bounds.");
        }
    }
    public sealed class WorkflowProposal
    {
        public string Id { get; set; } = "";
        public string State { get; set; } = "queued";
        public DateTimeOffset CreatedUtc { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
        public string ExpectedConfigRevision { get; set; } = "";
        public string ConfiguredModel { get; set; } = "";
        public SaveWorkflowTemplateRequest? Draft { get; set; }
        public string? ErrorCode { get; set; }
    }

    // Internal to proposal validation; never returned to the model or the API consumer.
    public sealed class ProposalProject
    {
        public string Id { get; set; } = "";
        public string Revision { get; set; } = "";
        public string? StandaloneKey { get; set; }
        public bool RequiresQaPlan { get; set; }
        public Dictionary<Stage,string>? ConfiguredModels { get; set; }
    }

    public static class WorkflowProposalParser
    {
        public const int MaxResponseChars=32768;
        public const int MaxDraftBytes=60000; // keep ordinary template save requests within existing 64 KiB request cap
        static void ExactObject(JsonElement e, params string[] names)
        {
            if(e.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Object expected.");
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var p in e.EnumerateObject())
                if(!names.Contains(p.Name,StringComparer.Ordinal) || !seen.Add(p.Name))throw new ArgumentException("Unexpected or duplicate field.");
            if(seen.Count!=names.Length)throw new ArgumentException("Missing required field.");
        }
        static string Read(JsonElement e,string key,int max)
        {
            var v=e.GetProperty(key);
            if(v.ValueKind!=JsonValueKind.String || !WorkflowProposalRequest.Text(v.GetString(),max))throw new ArgumentException("Invalid string.");
            return v.GetString()!;
        }
        public static SaveWorkflowTemplateRequest Parse(string response, WorkflowProposalRequest request, IReadOnlyDictionary<string,ProposalProject> projects)
        {
            request.Validate();
            if(response==null || response.Length==0 || response.Length>MaxResponseChars)throw new ArgumentException("Invalid response size.");
            if(projects.Count!=request.AllowedProjectIds.Count || request.AllowedProjectIds.Any(id=>!projects.TryGetValue(id,out var owner)||owner.Id!=id))
                throw new ArgumentException("Invalid owner allowlist snapshot.");
            using var doc=JsonDocument.Parse(response,new JsonDocumentOptions{MaxDepth=12,AllowTrailingCommas=false,CommentHandling=JsonCommentHandling.Disallow});
            var root=doc.RootElement;ExactObject(root,"nodes");
            var array=root.GetProperty("nodes");
            if(array.ValueKind!=JsonValueKind.Array || array.GetArrayLength()<1 || array.GetArrayLength()>32)
                throw new ArgumentException("Invalid node count.");
            var draft=new SaveWorkflowTemplateRequest{Name=request.Name.Trim(),ExpectedConfigRevision=request.ExpectedConfigRevision};
            int edges=0;
            foreach(var n in array.EnumerateArray())
            {
                ExactObject(n,"id","projectId","goal","dependencies");
                string id=Read(n,"id",64), project=Read(n,"projectId",64),goal=Read(n,"goal",1500);
                if(!WorkflowProposalRequest.Id(id)||!WorkflowProposalRequest.Id(project)||!projects.TryGetValue(project,out var p)||
                    !TestEvidence.IsDigest(p.Revision))throw new ArgumentException("Unknown project or invalid identity.");
                var node=new WorkflowNode{Id=id,ProjectId=project,Goal=goal.Trim(),ProfileRevision=p.Revision,RequiresQaPlan=p.RequiresQaPlan,
                    ConfiguredModels=p.ConfiguredModels?.ToDictionary(x=>x.Key,x=>x.Value)};
                var deps=n.GetProperty("dependencies");
                if(deps.ValueKind!=JsonValueKind.Array || (edges+=deps.GetArrayLength())>128)throw new ArgumentException("Invalid dependency count.");
                foreach(var edge in deps.EnumerateArray())
                {
                    ExactObject(edge,"nodeId","kind");
                    string target=Read(edge,"nodeId",64),kind=Read(edge,"kind",40);
                    if(!WorkflowProposalRequest.Id(target))throw new ArgumentException("Invalid dependency identity.");
                    var k=kind=="orderOnly"?WorkflowDependencyKind.OrderOnly:kind=="requiresIntegratedCandidate"?WorkflowDependencyKind.RequiresIntegratedCandidate:
                        throw new ArgumentException("Invalid dependency kind.");
                    node.Dependencies.Add(new WorkflowDependency{NodeId=target,Kind=k});
                }
                draft.Nodes.Add(node);
            }
            if(draft.Nodes.Select(x=>x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=draft.Nodes.Count)
                throw new ArgumentException("Ambiguous case-insensitive node identity.");
            JobStore.ValidateWorkflowDraft(draft);
            var byNode=draft.Nodes.ToDictionary(n=>n.Id,StringComparer.Ordinal);
            foreach(var n in draft.Nodes)
                foreach(var d in n.Dependencies.Where(x=>x.Kind==WorkflowDependencyKind.RequiresIntegratedCandidate))
                {
                    var first=projects[n.ProjectId].StandaloneKey;
                    var second=projects[byNode[d.NodeId].ProjectId].StandaloneKey;
                    if(first==null||second==null||!string.Equals(first,second,StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Integrated dependency requires same verified standalone repository.");
                }
            if(JsonSerializer.SerializeToUtf8Bytes(draft,JobStore.Json).Length>MaxDraftBytes)
                throw new ArgumentException("Draft exceeds save limit.");
            return draft;
        }

        public static JsonObject Schema(IReadOnlyList<string> allowed)
        {
            JsonArray Strings(IEnumerable<string> values)=>new JsonArray(values.Select(x=>(JsonNode?)JsonValue.Create(x)).ToArray());
            JsonObject Text(int max)=>new JsonObject{["type"]="string",["maxLength"]=max};
            JsonObject Object(JsonObject fields,params string[] required)=>new JsonObject{["type"]="object",["additionalProperties"]=false,["required"]=Strings(required),["properties"]=fields};
            JsonObject ArrayOf(JsonObject items,int max,int? min=null)
            {
                var array=new JsonObject{["type"]="array",["maxItems"]=max,["items"]=items};
                if(min.HasValue)array["minItems"]=min.Value;
                return array;
            }
            var dependency=Object(new JsonObject{["nodeId"]=Text(64),["kind"]=new JsonObject{["type"]="string",["enum"]=Strings(new[]{"orderOnly","requiresIntegratedCandidate"})}},"nodeId","kind");
            var node=Object(new JsonObject{["id"]=Text(64),["projectId"]=new JsonObject{["type"]="string",["enum"]=Strings(allowed)},
                ["goal"]=Text(1500),["dependencies"]=ArrayOf(dependency,128)},"id","projectId","goal","dependencies");
            var schema=Object(new JsonObject{["nodes"]=ArrayOf(node,32,1)},"nodes");
            return schema;
        }
        public static string Prompt(WorkflowProposalRequest request,IReadOnlyDictionary<string,ProposalProject> projects)
        {
            // Same-repository equivalence classes represented by approved project IDs only; never include physical key/path.
            var groups=projects.Values.Where(p=>p.StandaloneKey!=null).GroupBy(p=>p.StandaloneKey!,StringComparer.OrdinalIgnoreCase)
                .Select(g=>g.Select(p=>p.Id).OrderBy(id=>id,StringComparer.Ordinal).ToArray()).ToArray();
            return JsonSerializer.Serialize(new { name=request.Name,goal=request.Goal,allowedProjectIds=request.AllowedProjectIds,
                verifiedSameRepositoryGroups=groups },JobStore.Json);
        }
    }

    public sealed class WorkflowProposalException : Exception
    {
        public string Code { get; }
        public WorkflowProposalException(string code) : base("Proposal refused.") =>
            Code=new[]{"timeout","invalidResponse","profileChanged","policyDenied","modelUnavailable","outputLimit"}.Contains(code,StringComparer.Ordinal)?code:"modelUnavailable";
    }

    // Ephemeral proposals are independent of the workflow/JobStore. An uncooperative call retains its active slot until it exits.
    public sealed class WorkflowProposalRegistry : IDisposable
    {
        sealed class Entry
        {
            public WorkflowProposal Value=new WorkflowProposal();
            public CancellationTokenSource Stop=new CancellationTokenSource();
            public Stopwatch Age=Stopwatch.StartNew();
        }
        readonly object gate=new object();
        readonly Dictionary<string,Entry> records=new Dictionary<string,Entry>(StringComparer.Ordinal);
        Entry? active;
        bool disposed;
        public bool Busy { get { lock(gate)return active!=null; } }
        static WorkflowProposal Copy(WorkflowProposal value)=>JsonSerializer.Deserialize<WorkflowProposal>(JsonSerializer.Serialize(value,JobStore.Json),JobStore.Json)!;
        static bool Pending(WorkflowProposal p)=>p.State=="queued"||p.State=="running";
        void Prune(bool beforeStart=false)
        {
            var terminal=records.Values.Where(e=>e!=active&&!Pending(e.Value)).OrderBy(e=>e.Value.UpdatedUtc).ToArray();
            foreach(var e in terminal)
                if(DateTimeOffset.UtcNow-e.Value.UpdatedUtc>TimeSpan.FromMinutes(15) || (beforeStart && records.Count>=16))
                    records.Remove(e.Value.Id);
        }
        Entry Find(string id)
        {
            if(disposed)throw new ObjectDisposedException(nameof(WorkflowProposalRegistry));
            Prune();
            if(!Guid.TryParseExact(id,"N",out var guid)||guid.ToString("N")!=id||!records.TryGetValue(id,out var e))
                throw new KeyNotFoundException("Proposal not found.");
            return e;
        }
        public WorkflowProposal Start(WorkflowProposalRequest request,string configuredModel,Func<CancellationToken,Task<SaveWorkflowTemplateRequest>> generate)
        {
            request.Validate();
            if(generate==null)throw new ArgumentNullException(nameof(generate));
            Entry e; WorkflowProposal snapshot;
            lock(gate)
            {
                if(disposed)throw new ObjectDisposedException(nameof(WorkflowProposalRegistry));
                if(active!=null)throw new InvalidOperationException("One proposal generation already active.");
                Prune(true);
                var now=DateTimeOffset.UtcNow;
                e=new Entry{Value=new WorkflowProposal{Id=Guid.NewGuid().ToString("N"),CreatedUtc=now,UpdatedUtc=now,
                    ExpectedConfigRevision=request.ExpectedConfigRevision,ConfiguredModel=configuredModel}};
                records.Add(e.Value.Id,e);active=e;snapshot=Copy(e.Value);
            }
            // Never hold gate while running transport or calling a coordinator callback.
            int seconds=request.TimeoutSeconds;
            _=Task.Run(()=>Execute(e,seconds,generate));
            return snapshot;
        }
        async Task Execute(Entry e,int seconds,Func<CancellationToken,Task<SaveWorkflowTemplateRequest>> generate)
        {
            try
            {
                var deadline=TimeSpan.FromSeconds(seconds);
                lock(gate)
                {
                    if(!Pending(e.Value))return;
                    if(e.Age.Elapsed>=deadline){Seal(e,"failed","timeout");return;}
                    e.Value.State="running";e.Value.UpdatedUtc=DateTimeOffset.UtcNow;
                }
                // Seal independently of any HTTP abort callback, which could block on .NET Framework.
                var remaining=deadline-e.Age.Elapsed;
                using var timeout=new Timer(_=>{
                    bool cancel;
                    lock(gate){cancel=Pending(e.Value);if(cancel)Seal(e,"failed","timeout");}
                    if(cancel)Signal(e);
                },null,remaining>TimeSpan.Zero?remaining:TimeSpan.Zero,Timeout.InfiniteTimeSpan);
                var draft=await generate(e.Stop.Token).ConfigureAwait(false);
                lock(gate)
                {
                    if(!Pending(e.Value)||e.Stop.IsCancellationRequested)return;
                    if(e.Age.Elapsed>=deadline){Seal(e,"failed","timeout");return;}
                    if(draft==null||draft.ExpectedConfigRevision!=e.Value.ExpectedConfigRevision)
                        Seal(e,"failed","profileChanged");
                    else { e.Value.Draft=JsonSerializer.Deserialize<SaveWorkflowTemplateRequest>(JsonSerializer.Serialize(draft,JobStore.Json),JobStore.Json)!; e.Value.State="ready";e.Value.UpdatedUtc=DateTimeOffset.UtcNow; }
                    if(active==e)active=null;
                }
            }
            catch(Exception ex)
            {
                lock(gate)if(Pending(e.Value)) Seal(e,"failed",(e.Stop.IsCancellationRequested||e.Age.Elapsed>=TimeSpan.FromSeconds(seconds))?"timeout":
                    ex is WorkflowProposalException refusal?refusal.Code:"modelUnavailable");
            }
            finally
            {
                lock(gate){if(active==e)active=null;}
                e.Stop.Dispose();
            }
        }
        static void Seal(Entry e,string state,string code)
        {e.Value.State=state;e.Value.ErrorCode=code;e.Value.Draft=null;e.Value.UpdatedUtc=DateTimeOffset.UtcNow;}
        public WorkflowProposal Get(string id){lock(gate)return Copy(Find(id).Value);}
        public WorkflowProposal Cancel(string id)
        {
            Entry e; WorkflowProposal result; bool signal;
            lock(gate)
            {
                e=Find(id);signal=Pending(e.Value);
                if(signal||e.Value.State=="ready")Seal(e,"cancelled","cancelled");
                result=Copy(e.Value);
            }
            if(signal) Signal(e);
            return result;
        }
        static void Signal(Entry e)
        {
            // Cancellation callbacks may wait for synchronous HTTP abort on older frameworks; don't block the API response.
            _=Task.Run(()=>{try{e.Stop.Cancel();}catch(ObjectDisposedException){}catch(AggregateException){}});
        }
        public void Dispose()
        {
            Entry? e;
            lock(gate)
            {
                if(disposed)return;disposed=true;e=active;
                if(e!=null&&Pending(e.Value))Seal(e,"cancelled","cancelled");
                records.Clear();
            }
            if(e!=null)Signal(e);
        }
    }
}
