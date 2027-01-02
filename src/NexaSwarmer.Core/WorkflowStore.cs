using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace NexaSwarmer.Core
{
    public sealed partial class JobStore
    {
        readonly Dictionary<string,WorkflowTemplate> templates = new Dictionary<string,WorkflowTemplate>(StringComparer.Ordinal);
        readonly Dictionary<string,WorkflowSchedule> schedules = new Dictionary<string,WorkflowSchedule>(StringComparer.Ordinal);
        readonly Dictionary<string,WorkflowOccurrence> occurrences = new Dictionary<string,WorkflowOccurrence>(StringComparer.Ordinal);
        static T Copy<T>(T item) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(item, Json), Json)!;
        static T Parse<T>(string json) where T : class => JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidDataException("Null workflow record.");
        static string TemplateKey(string id, int revision) => id + ":" + revision;
        static string ScheduledKey(string schedule, int sequence) => "s" + schedule + "-" + sequence;
        static bool SameModels(Dictionary<Stage,string>? a,Dictionary<Stage,string>? b) => a==null||b==null ? a==null&&b==null : a.Count==b.Count && a.All(x=>b.TryGetValue(x.Key,out var value)&&value==x.Value);
        static string ManualKey(string request) => "m" + request;
        static WorkflowRecord Record<T>(string kind, string key, T value, bool update=false) => new WorkflowRecord(kind,key,JsonSerializer.Serialize(value, Json),update);

        public static void ValidateWorkflowDraft(SaveWorkflowTemplateRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128 ||
                (request.Provenance.HasValue && !Enum.IsDefined(typeof(RunProvenance), request.Provenance.Value)) || request.Nodes == null || request.Nodes.Count < 1 || request.Nodes.Count > 32 || request.Nodes.Any(n=>n==null))
                throw new ArgumentException("Template requires a name and 1–32 nodes.");
            var nodes = new Dictionary<string,WorkflowNode>(StringComparer.Ordinal);
            int edges=0;
            foreach(var node in request.Nodes)
            {
                ValidateId(node.Id); ValidateId(node.ProjectId);
                if (nodes.ContainsKey(node.Id) || string.IsNullOrWhiteSpace(node.Goal) || node.Goal.Length > 16000 ||
                    string.IsNullOrWhiteSpace(node.ProfileRevision) || node.ProfileRevision.Length > 128 ||
                    (node.ConfiguredModels != null && node.ConfiguredModels.Any(m=>!ProjectProfile.IsModelRole(m.Key)||string.IsNullOrWhiteSpace(m.Value)||m.Value.Length>256||m.Value.Any(char.IsControl))) || node.Dependencies == null || node.Dependencies.Any(d=>d==null))
                    throw new ArgumentException("Invalid or duplicate workflow node.");
                nodes.Add(node.Id,node);
                if ((edges+=node.Dependencies.Count)>128) throw new ArgumentException("Maximum 128 dependency edges.");
            }
            foreach(var node in nodes.Values)
            {
                var seen=new HashSet<string>(StringComparer.Ordinal);
                foreach(var edge in node.Dependencies)
                    if (edge.NodeId==null || edge.NodeId==node.Id || !nodes.ContainsKey(edge.NodeId) || !seen.Add(edge.NodeId) ||
                        !Enum.IsDefined(typeof(WorkflowDependencyKind),edge.Kind))
                        throw new ArgumentException("Invalid, missing or duplicate dependency.");
            }
            var visiting=new HashSet<string>(StringComparer.Ordinal); var complete=new HashSet<string>(StringComparer.Ordinal);
            void Visit(string id)
            {
                if (complete.Contains(id)) return;
                if (!visiting.Add(id)) throw new ArgumentException("Workflow dependencies contain a cycle.");
                foreach(var dependency in nodes[id].Dependencies) Visit(dependency.NodeId);
                visiting.Remove(id); complete.Add(id);
            }
            foreach(var id in nodes.Keys) Visit(id);
        }

        public WorkflowTemplate SaveTemplate(SaveWorkflowTemplateRequest request)
        {
            ValidateWorkflowDraft(request);
            lock(gate)
            {
                CheckAlive();
                string id=request.TemplateId??Guid.NewGuid().ToString("N");
                ValidateId(id);
                var latest=templates.Values.Where(t=>t.Id==id).OrderByDescending(t=>t.Revision).FirstOrDefault();
                if (request.TemplateId!=null && (latest==null || latest.Revision!=request.ExpectedRevision) ||
                    request.TemplateId==null && request.ExpectedRevision.HasValue) throw new InvalidOperationException("Template revision changed.");
                if (latest==null && templates.Values.Select(t=>t.Id).Distinct().Count()>=100) throw new InvalidOperationException("Maximum 100 template IDs.");
                if (latest?.Revision>=1000) throw new InvalidOperationException("Maximum 1000 revisions per template.");
                var t=new WorkflowTemplate { Id=id, Revision=(latest?.Revision??0)+1, Name=request.Name.Trim(), CreatedUtc=DateTimeOffset.UtcNow, Provenance=request.Provenance, Nodes=Copy(request.Nodes) };
                var key=TemplateKey(t.Id,t.Revision); CommitWorkflow(new[]{Record("template",key,t)},Array.Empty<Job>());
                templates.Add(key,Copy(t)); return Copy(t);
            }
        }

        WorkflowTemplate FindTemplate(string id,int revision)
        {
            ValidateId(id);
            if (!templates.TryGetValue(TemplateKey(id,revision),out var template)) throw new KeyNotFoundException("Template revision not found.");
            return template;
        }
        public WorkflowTemplate Template(string id,int revision) { lock(gate) { CheckAlive(); return Copy(FindTemplate(id,revision)); } }
        public IReadOnlyList<WorkflowTemplate> Templates()
        {
            lock(gate) { CheckAlive(); return templates.Values.GroupBy(t=>t.Id).Select(g=>g.OrderByDescending(t=>t.Revision).First()).OrderByDescending(t=>t.CreatedUtc).Select(Copy).ToArray(); }
        }

        public WorkflowOccurrence? FindManualOccurrence(RunWorkflowTemplateRequest request)        {
            if(request==null || !request.Confirmed || !Guid.TryParseExact(request.RequestId,"N",out var guid)) throw new ArgumentException("Explicit approval and stable request ID required.");
            lock(gate)
            {
                CheckAlive();
                if(!occurrences.TryGetValue(ManualKey(guid.ToString("N")),out var o))return null;
                if(o.TemplateId!=request.TemplateId || o.TemplateRevision!=request.Revision || o.ScheduleId!=null)
                    throw new InvalidOperationException("Request already used for another template.");
                return View(o);
            }
        }

        public WorkflowOccurrence RunTemplate(RunWorkflowTemplateRequest request)
        {
            if (request==null || !request.Confirmed || !Guid.TryParseExact(request.RequestId,"N",out var guid)) throw new ArgumentException("Explicit approval and stable request ID required.");
            lock(gate)
            {
                CheckAlive();
                var template=FindTemplate(request.TemplateId,request.Revision);
                string key=ManualKey(guid.ToString("N"));
                if (occurrences.TryGetValue(key,out var existing))
                {
                    if (existing.TemplateId!=template.Id || existing.TemplateRevision!=template.Revision || existing.ScheduleId!=null) throw new InvalidOperationException("Request already used for another template.");
                    return View(existing);
                }
                if (HasActive(template.Id)) throw new InvalidOperationException("A workflow occurrence still has active or unapproved jobs.");
                var result=NewOccurrence(template,key,DateTimeOffset.UtcNow,null,null,null);
                CommitOccurrence(result,template,null);
                return View(result);
            }
        }

        static void ValidateSchedule(WorkflowSchedule s)
        {
            if (s.StartUtc.Offset!=TimeSpan.Zero || s.IntervalMinutes<5 || s.IntervalMinutes>43200 || s.MaxOccurrences<1 || s.MaxOccurrences>100 ||
                s.GraceMinutes<0 || s.GraceMinutes>60 || s.GraceMinutes>s.IntervalMinutes || s.NextSequence<0 || s.NextSequence>s.MaxOccurrences || (s.AcknowledgedFailureSequence.HasValue && (s.AcknowledgedFailureSequence.Value<0 || s.AcknowledgedFailureSequence.Value>=s.NextSequence)))
                throw new ArgumentException("Invalid UTC interval, grace or finite occurrence count.");
            try { _=s.StartUtc.AddMinutes((long)s.IntervalMinutes*s.MaxOccurrences); }
            catch(ArgumentOutOfRangeException) { throw new ArgumentException("Schedule end exceeds date range."); }
        }
        public WorkflowSchedule CreateSchedule(CreateWorkflowScheduleRequest request)
        {
            if(request==null) throw new ArgumentNullException(nameof(request));
            lock(gate)
            {
                CheckAlive();
                FindTemplate(request.TemplateId,request.Revision);
                if(schedules.Count>=100) throw new InvalidOperationException("Maximum 100 schedules.");
                var s=new WorkflowSchedule { Id=Guid.NewGuid().ToString("N"), Version=1, TemplateId=request.TemplateId, TemplateRevision=request.Revision,
                    StartUtc=request.StartUtc, IntervalMinutes=request.IntervalMinutes, MaxOccurrences=request.MaxOccurrences, GraceMinutes=request.GraceMinutes,
                    Enabled=request.Confirmed, Reason=request.Confirmed?null:"Awaiting explicit activation." };
                ValidateSchedule(s);
                CommitWorkflow(new[]{Record("schedule",s.Id,s)},Array.Empty<Job>()); schedules.Add(s.Id,Copy(s)); return Copy(s);
            }
        }
        public WorkflowSchedule SetScheduleEnabled(string id, SetWorkflowScheduleEnabledRequest request)
        {
            lock(gate)
            {
                CheckAlive(); ValidateId(id);
                if(!schedules.TryGetValue(id,out var existing)) throw new KeyNotFoundException("Schedule not found.");
                if(request==null || request.ExpectedVersion!=existing.Version) throw new InvalidOperationException("Schedule changed.");
                if(request.Enabled && (!request.Confirmed || existing.NextSequence>=existing.MaxOccurrences)) throw new InvalidOperationException("Explicit activation and remaining occurrences required.");
                var next=Copy(existing); next.Enabled=request.Enabled; next.Version=checked(next.Version+1); next.Reason=request.Enabled?null:"Paused by owner.";
                if(request.Enabled && HasFailedPrevious(existing))
                {
                    var previous=occurrences.Values.Where(o=>o.ScheduleId==existing.Id && o.NodeJobs.Count>0).OrderByDescending(o=>o.Sequence).First();
                    if(previous.NodeJobs.Values.Any(id=>!Terminal(jobs[id])))
                        throw new InvalidOperationException("Cancel blocked successor jobs and retire any interrupted lease before reactivating.");
                    next.AcknowledgedFailureSequence=previous.Sequence;
                }
                SaveSchedule(next); return Copy(next);
            }
        }
        public IReadOnlyList<WorkflowSchedule> Schedules()
        { lock(gate) { CheckAlive(); return schedules.Values.OrderBy(s=>s.StartUtc).Select(Copy).ToArray(); } }
        public WorkflowOccurrence Occurrence(string id)
        { lock(gate) { CheckAlive(); ValidateId(id); return View(occurrences.TryGetValue(id,out var o)?o:throw new KeyNotFoundException("Occurrence not found.")); } }
        public IReadOnlyList<WorkflowOccurrence> Occurrences()
        { lock(gate) { CheckAlive(); return occurrences.Values.OrderByDescending(o=>o.CreatedUtc).ThenByDescending(o=>o.DueUtc).Take(100).Select(View).ToArray(); } }

        static bool Terminal(Job j)=>j.Lease==null && (j.Stage==Stage.Approved || j.Stage==Stage.Cancelled || j.Stage==Stage.Failed);
        bool HasActive(string templateId)=>occurrences.Values.Any(o=>o.TemplateId==templateId && o.NodeJobs.Values.Any(id=>!Terminal(jobs[id])));
        bool HasFailedPrevious(WorkflowSchedule schedule)
        {
            var previous=occurrences.Values.Where(o=>o.ScheduleId==schedule.Id && o.NodeJobs.Count>0).OrderByDescending(o=>o.Sequence).FirstOrDefault();
            return previous!=null && previous.Sequence!=schedule.AcknowledgedFailureSequence && previous.NodeJobs.Values.Any(id=>jobs[id].Stage==Stage.Failed || jobs[id].Stage==Stage.Cancelled || jobs[id].Stage==Stage.Interrupted);
        }
        void SaveSchedule(WorkflowSchedule s)
        {
            CommitWorkflow(new[]{Record("schedule",s.Id,s,true)},Array.Empty<Job>());
            schedules[s.Id]=Copy(s);
        }
        // At most one due slot per schedule per tick. A persisted cursor prevents clock
        // rollback and response loss from materializing a second occurrence.
        public void MaterializeDue(DateTimeOffset now, Func<WorkflowTemplate,string?> validate)
        {
            lock(gate)
            {
                CheckAlive(); if(jobs.Values.Any(j=>j.Stage==Stage.Interrupted)) return;
                foreach(var current in schedules.Values.Where(s=>s.Enabled && s.NextSequence<s.MaxOccurrences && s.StartUtc.AddMinutes((long)s.IntervalMinutes*s.NextSequence)<=now).OrderBy(s=>s.StartUtc.AddMinutes((long)s.IntervalMinutes*s.NextSequence)).Take(4).ToArray())
                {
                    var due=current.StartUtc.AddMinutes((long)current.IntervalMinutes*current.NextSequence);
                    if(due>now) continue;
                    var template=FindTemplate(current.TemplateId,current.TemplateRevision);
                    var reason=validate(Copy(template));
                    if(reason!=null || HasFailedPrevious(current))
                    {
                        var paused=Copy(current); paused.Enabled=false; paused.Version=checked(paused.Version+1);
                        paused.Reason=reason??"Previous occurrence failed or was cancelled; inspect and approve a new schedule or explicitly resume.";
                        // Explicit resume after a terminal failed occurrence permits later slots
                        // only after its unfinished dependent jobs are cancelled.
                        SaveSchedule(paused); continue;
                    }
                    var next=Copy(current); next.NextSequence++; next.Version=checked(next.Version+1);
                    if(next.NextSequence==next.MaxOccurrences) { next.Enabled=false; next.Reason="Finite schedule exhausted."; }
                    string? skip=(now-due).TotalMinutes>current.GraceMinutes?"Missed grace window; no catch-up.":
                        HasActive(template.Id)?"Previous occurrence still active; no overlap.":null;
                    var result=NewOccurrence(template,ScheduledKey(current.Id,current.NextSequence),due,current.Id,current.NextSequence,skip);
                    CommitOccurrence(result,template,next);
                }
            }
        }
        static WorkflowOccurrence NewOccurrence(WorkflowTemplate template,string id,DateTimeOffset due,string? schedule,int? sequence,string? skip)
        {
            return new WorkflowOccurrence { Id=id, TemplateId=template.Id, TemplateRevision=template.Revision, ScheduleId=schedule, Sequence=sequence,
                DueUtc=due, CreatedUtc=DateTimeOffset.UtcNow, State=skip==null?"queued":"skipped", Reason=skip };
        }
        void CommitOccurrence(WorkflowOccurrence o,WorkflowTemplate template,WorkflowSchedule? next)
        {
            var created=new List<Job>();
            if(o.State!="skipped")
                foreach(var n in template.Nodes)
                {
                    var job=new Job{Id=Guid.NewGuid().ToString("N"),ProjectId=n.ProjectId,Goal=n.Goal,ProfileRevision=n.ProfileRevision,RequiresQaPlan=n.RequiresQaPlan,
                        WorkflowOccurrenceId=o.Id,WorkflowNodeId=n.Id,Provenance=template.Provenance,ConfiguredModels=n.ConfiguredModels?.ToDictionary(m=>m.Key,m=>m.Value),Stage=Stage.Plan,CreatedUtc=o.CreatedUtc,UpdatedUtc=o.CreatedUtc};
                    o.NodeJobs.Add(n.Id,job.Id); created.Add(job);
                }
            var records=new List<WorkflowRecord>{Record("occurrence",o.Id,o)};
            if(next!=null) records.Add(Record("schedule",next.Id,next,true));
            CommitWorkflow(records,created);
            occurrences.Add(o.Id,Copy(o)); foreach(var job in created) jobs.Add(job.Id,Clone(job));
            if(created.Count>0) InvalidateReads();
            if(next!=null) schedules[next.Id]=Copy(next);
        }
        void CommitWorkflow(IReadOnlyList<WorkflowRecord> records,IReadOnlyList<Job> created)
        {
            try { database.SaveWorkflowBatch(records,created.ToDictionary(j=>j.Id,j=>JsonSerializer.Serialize(j,Json),StringComparer.Ordinal)); }
            catch { faulted=true; throw; }
        }

        bool TryWorkflowPrerequisites(Job job,out List<(WorkflowDependencyKind Kind,Job Job)> dependencies,out string status)
        {
            dependencies=new List<(WorkflowDependencyKind,Job)>(); status="queued";
            if(job.WorkflowOccurrenceId==null) return true;
            var o=occurrences[job.WorkflowOccurrenceId]; var template=FindTemplate(o.TemplateId,o.TemplateRevision);
            var node=template.Nodes.Single(n=>n.Id==job.WorkflowNodeId);
            foreach(var edge in node.Dependencies)
            {
                var predecessor=jobs[o.NodeJobs[edge.NodeId]];
                if(predecessor.Stage==Stage.Cancelled || predecessor.Stage==Stage.Failed || predecessor.Stage==Stage.Interrupted)
                { status="blockedFailedDependency";return false; }
                if(predecessor.Stage!=Stage.Approved || !IsCommit(predecessor.CandidateSha) || predecessor.VerifiedSha!=predecessor.CandidateSha)
                { status="waitingDependency";return false; }
                dependencies.Add((edge.Kind,predecessor));
            }
            return true;
        }
        public IReadOnlyList<(WorkflowDependencyKind Kind,Job Job)> WorkflowPrerequisites(string jobId)
        {
            lock(gate)
            {
                var j=Lookup(jobId);
                if(!TryWorkflowPrerequisites(j,out var deps,out _)) throw new InvalidOperationException("Dependency not satisfied.");
                return deps.Select(d=>(d.Kind,Clone(d.Job))).ToArray();
            }
        }
        readonly Dictionary<string,string> admissionStatus = new Dictionary<string,string>(StringComparer.Ordinal);
        WorkflowOccurrence View(WorkflowOccurrence item)
        {
            var o=Copy(item); if(o.State=="skipped") return o;
            foreach(var pair in o.NodeJobs)
            {
                var j=jobs[pair.Value]; string state;
                if(j.Lease!=null)state="active";
                else if(j.Stage==Stage.AwaitingApproval)state="waitingApproval";
                else if(Terminal(j)||j.Stage==Stage.Interrupted)state=j.Stage.ToString().ToLowerInvariant();
                else if(!TryWorkflowPrerequisites(j,out _,out var dependency))state=dependency;
                else state=admissionStatus.TryGetValue(j.Id,out var admission)?admission:"queued";
                o.NodeStatuses[pair.Key]=state;
            }
            if(o.NodeJobs.Values.All(id=>jobs[id].Stage==Stage.Approved && jobs[id].Lease==null))o.State="approved";
            else if(o.NodeStatuses.Values.Any(s=>s=="failed"||s=="interrupted"||s=="blockedFailedDependency"||s=="cancelled"))o.State="blocked";
            else if(o.NodeStatuses.Values.Any(s=>s=="active"))o.State="active";
            else if(o.NodeStatuses.Values.Any(s=>s=="waitingApproval"))o.State="waitingApproval";
            else o.State="queued";
            return o;
        }
        void LoadWorkflows(IReadOnlyList<WorkflowRecord> records)
        {
            foreach(var record in records)
            {
                switch(record.Kind)
                {
                    case "template":
                        var t=Parse<WorkflowTemplate>(record.Payload); ValidateId(t.Id);
                        ValidateWorkflowDraft(new SaveWorkflowTemplateRequest{Name=t.Name,Nodes=t.Nodes,Provenance=t.Provenance});
                        if(t.Revision<1||record.Key!=TemplateKey(t.Id,t.Revision))throw new InvalidDataException("Invalid template key.");
                        templates.Add(record.Key,t);break;
                    case "schedule":
                        var s=Parse<WorkflowSchedule>(record.Payload);ValidateId(s.Id);ValidateSchedule(s);
                        if(record.Key!=s.Id||s.Version<1)throw new InvalidDataException("Invalid schedule key.");
                        schedules.Add(s.Id,s);break;
                    case "occurrence":
                        var o=Parse<WorkflowOccurrence>(record.Payload);ValidateId(o.Id);
                        if(record.Key!=o.Id||o.NodeJobs==null||o.NodeStatuses==null)throw new InvalidDataException("Invalid occurrence key.");
                        occurrences.Add(o.Id,o);break;
                    default:throw new InvalidDataException("Unknown workflow record kind.");
                }
            }
            foreach(var s in schedules.Values)
            {
                FindTemplate(s.TemplateId,s.TemplateRevision);
                for(int i=0;i<s.NextSequence;i++)
                    if(!occurrences.ContainsKey(ScheduledKey(s.Id,i)))throw new InvalidDataException("Missing scheduled receipt.");
            }
            var linked=new HashSet<string>(StringComparer.Ordinal);
            foreach(var o in occurrences.Values)
            {
                var t=FindTemplate(o.TemplateId,o.TemplateRevision);
                if(o.ScheduleId!=null)
                {
                    if(!schedules.TryGetValue(o.ScheduleId,out var schedule)||!o.Sequence.HasValue||o.Sequence.Value<0||o.Sequence.Value>=schedule.NextSequence||
                        o.Id!=ScheduledKey(schedule.Id,o.Sequence.Value)||o.TemplateId!=schedule.TemplateId||o.TemplateRevision!=schedule.TemplateRevision||
                        o.DueUtc!=schedule.StartUtc.AddMinutes((long)schedule.IntervalMinutes*o.Sequence.Value))throw new InvalidDataException("Invalid scheduled occurrence binding.");
                }
                else if(o.Sequence.HasValue||!o.Id.StartsWith("m",StringComparison.Ordinal)||!Guid.TryParseExact(o.Id.Substring(1),"N",out _))throw new InvalidDataException("Invalid manual occurrence.");
                if(o.State=="skipped")
                { if(o.NodeJobs.Count!=0||o.ScheduleId==null)throw new InvalidDataException("Skipped occurrence contains work."); continue; }
                if(o.State!="queued"||o.NodeJobs.Count!=t.Nodes.Count)throw new InvalidDataException("Incomplete occurrence.");
                foreach(var n in t.Nodes)
                    if(!o.NodeJobs.TryGetValue(n.Id,out var id)||!jobs.TryGetValue(id,out var j)||!linked.Add(id)||
                        j.WorkflowOccurrenceId!=o.Id||j.WorkflowNodeId!=n.Id||j.ProjectId!=n.ProjectId||j.ProfileRevision!=n.ProfileRevision||j.Goal!=n.Goal||j.RequiresQaPlan!=n.RequiresQaPlan||j.Provenance!=t.Provenance||!SameModels(j.ConfiguredModels,n.ConfiguredModels))
                        throw new InvalidDataException("Workflow job binding corrupted.");
            }
            foreach(var job in jobs.Values)
                if((job.WorkflowOccurrenceId!=null||job.WorkflowNodeId!=null)&&!linked.Contains(job.Id))throw new InvalidDataException("Orphaned workflow job.");
        }
    }
}


