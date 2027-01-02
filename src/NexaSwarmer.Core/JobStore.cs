using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NexaSwarmer.Core
{
    /// <summary>Single-owner durable coordinator. An interrupted lease is never automatically replayed.</summary>
    public sealed partial class JobStore : IDisposable
    {
        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        const int MaxAttempts = 3;
        static readonly Regex Identifier = new Regex(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);
        static readonly Regex Commit = new Regex(@"\A(?:[a-f0-9]{40}|[a-f0-9]{64})\z", RegexOptions.CultureInvariant);
        readonly object gate = new object();
        readonly string root;
        readonly FileStream owner;
        readonly NexaDbJobPersistence database;
        readonly Dictionary<string, Job> jobs = new Dictionary<string, Job>(StringComparer.Ordinal);
        bool disposed;
        bool faulted;

        public JobStore(string directory)
        {
            root = Path.GetFullPath(directory);
            Directory.CreateDirectory(root);
            owner = new FileStream(Path.Combine(root, "store.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                string receipt = Path.Combine(root, "database.receipt");
                bool alreadyMigrated = File.Exists(receipt);
                string databasePath = Path.Combine(root, "jobs.db");
                if (alreadyMigrated && (!File.Exists(databasePath) || new FileInfo(databasePath).Length == 0))
                    throw new InvalidDataException("Migrated job database missing; restore verified backup, never reimport legacy files.");
                database = new NexaDbJobPersistence(root);
                var persisted = database.Initialize(() =>
                {
                    var legacy = new Dictionary<string,string>(StringComparer.Ordinal);
                    foreach (var file in Directory.EnumerateFiles(root, "*.job.json"))
                    {
                        var payload = File.ReadAllText(file);
                        var job = ParseStoredJob(Path.GetFileNameWithoutExtension(file).Replace(".job", ""), payload);
                        if (!string.Equals(Path.GetFileName(file), job.Id + ".job.json", StringComparison.Ordinal))
                            throw new InvalidDataException("Invalid legacy job identity.");
                        legacy.Add(job.Id, payload);
                    }
                    return legacy;
                }, allowInitialImport: !alreadyMigrated);
                foreach (var row in persisted.Jobs) jobs.Add(row.Key, ParseStoredJob(row.Key, row.Value));
                LoadWorkflows(persisted.Workflows);
                if (!File.Exists(receipt))
                {
                    using var marker = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    marker.WriteByte(1); marker.Flush(true);
                }
                foreach (var job in jobs.Values.Where(j => j.Lease != null).ToArray())
                {
                    var next = Clone(job);
                    RecordTermination(next, RunOutcome.Interrupted);
                    next.InterruptedStage = next.Stage;
                    next.Stage = Stage.Interrupted;
                    next.Lease = null;
                    next.VerifiedSha = null;
                    Save(next);
                }
            }
            catch { owner.Dispose(); throw; }
        }

        static Job ParseStoredJob(string id, string payload)
        {
            var job = JsonSerializer.Deserialize<Job>(payload, Json) ?? throw new InvalidDataException("Null job.");
            ValidateId(job.Id);
            if (job.SchemaVersion != 1 || !string.Equals(id, job.Id, StringComparison.Ordinal) ||
                !Enum.IsDefined(typeof(Stage), job.Stage) || job.History == null)
                throw new InvalidDataException("Invalid job schema or identity.");
            return job;
        }

        public static bool IsCommit(string? value) => value != null && Commit.IsMatch(value);
        static void ValidateId(string id)
        {
            if (id == null || !Identifier.IsMatch(id)) throw new ArgumentException("Invalid identifier.");
        }
        static Job Clone(Job j) => JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(j, Json), Json)!;
        void CheckAlive() { if (disposed) throw new ObjectDisposedException(nameof(JobStore)); if (faulted) throw new InvalidOperationException("Persistence uncertain; restart and inspect job state."); }
        Job Lookup(string id)
        {
            CheckAlive(); ValidateId(id);
            if (!jobs.TryGetValue(id, out var job)) throw new KeyNotFoundException("Job not found.");
            return job;
        }
        public Job Create(string projectId, string goal, string? profileRevision = null, bool requiresQaPlan = false, RunProvenance? provenance = null, IReadOnlyDictionary<Stage,string>? configuredModels = null)
        {
            ValidateId(projectId);
            if (provenance.HasValue && !Enum.IsDefined(typeof(RunProvenance),provenance.Value)) throw new ArgumentException("Invalid provenance.");
            if (configuredModels != null && configuredModels.Any(x=>!ProjectProfile.IsModelRole(x.Key) || string.IsNullOrWhiteSpace(x.Value) || x.Value.Length>256 || x.Value.Any(char.IsControl))) throw new ArgumentException("Invalid model snapshot.");
            if (string.IsNullOrWhiteSpace(goal) || goal.Length > 16000) throw new ArgumentException("Goal is required (maximum 16000 chars).");
            lock (gate)
            {
                CheckAlive();
                var job = new Job { Id = Guid.NewGuid().ToString("N"), ProjectId = projectId, Goal = goal.Trim(), ProfileRevision = profileRevision, RequiresQaPlan = requiresQaPlan, Provenance = provenance, ConfiguredModels = configuredModels?.ToDictionary(x=>x.Key,x=>x.Value), Stage = Stage.Plan, CreatedUtc = DateTimeOffset.UtcNow };
                Save(job); return Clone(job);
            }
        }
        // Published jobs are owned by the store and replaced, never edited in place.
        // Readers linearize at snapshot capture; expensive work runs outside the writer gate.
        Job[]? readSnapshot;
        long readGeneration;
        void InvalidateReads()
        {
            readSnapshot = null; performanceCache = null;
            unchecked { readGeneration++; }
        }
        Job[] CaptureJobs()
        {
            lock (gate) { CheckAlive(); return readSnapshot ?? (readSnapshot = jobs.Values.ToArray()); }
        }
        public Job Get(string id)
        {
            Job current; lock (gate) current = Lookup(id);
            return Clone(current);
        }
        public IReadOnlyList<Job> List() => CaptureJobs().OrderByDescending(j => j.CreatedUtc).Select(Clone).ToArray();

        static string BoardStatus(Job j)
        {
            if (j.Stage == Stage.Cancelled && j.Lease != null) return "cancelling";
            if (j.Stage == Stage.AwaitingApproval) return "approval";
            if (j.Stage == Stage.Interrupted) return "interrupted";
            if (j.Stage == Stage.Approved) return "approved";
            if (j.Stage == Stage.Cancelled) return "cancelled";
            if (j.Stage == Stage.Failed) return "failed";
            return j.Lease != null ? "running" : "queued";
        }
        static bool MatchesBoard(Job j, string state, string[] terms)
        {
            if (terms.Length == 0) return true;
            var fields = new[]{j.Id,j.ProjectId,j.Goal,j.CandidateSha,j.VerifiedSha,state,j.Stage.ToString()};
            return terms.All(t=>fields.Any(f=>f!=null && f.IndexOf(t,StringComparison.OrdinalIgnoreCase)>=0));
        }
        static Job CompactJob(Job j) => new Job {
            SchemaVersion=j.SchemaVersion,Id=j.Id,ProjectId=j.ProjectId,Goal=j.Goal,ProfileRevision=j.ProfileRevision,
            Provenance=j.Provenance,ConfiguredModels=j.ConfiguredModels?.ToDictionary(x=>x.Key,x=>x.Value),
            RequiresQaPlan=j.RequiresQaPlan,Stage=j.Stage,InterruptedStage=j.InterruptedStage,Lease=j.Lease,
            CandidateSha=j.CandidateSha,VerifiedSha=j.VerifiedSha,Attempts=j.Attempts,CreatedUtc=j.CreatedUtc,UpdatedUtc=j.UpdatedUtc,
            WorkflowOccurrenceId=j.WorkflowOccurrenceId,WorkflowNodeId=j.WorkflowNodeId,RequiredBaseSha=j.RequiredBaseSha,
            RequiredAncestorShas=j.RequiredAncestorShas?.ToList() ?? new List<string>()
        };
        public JobPage ListPage(int offset, int limit = 50, string? projectId = null, Stage? stage = null, string? search = null,
            string? status = null, string? boardSearch = null, bool compact = false)
        {
            if (offset < 0 || limit < 1 || limit > 100) throw new ArgumentOutOfRangeException(nameof(limit));
            if (projectId != null) ValidateId(projectId);
            if (stage.HasValue && !Enum.IsDefined(typeof(Stage), stage.Value)) throw new ArgumentException("Invalid stage.");
            if (search != null && search.Length > 256 || boardSearch != null && boardSearch.Length > 256) throw new ArgumentException("Search too long.");
            status=status?.ToLowerInvariant();
            if(status!=null && status!="all" && status!="queued" && status!="running" && status!="cancelling" &&
                status!="approval" && status!="approved" && status!="failed" && status!="interrupted" && status!="cancelled")
                throw new ArgumentException("Invalid board status.");
            var terms=(boardSearch??"").Split(new[]{' ','\t','\r','\n'},StringSplitOptions.RemoveEmptyEntries);
            var snapshot=CaptureJobs();
            var counts=new JobStatusCounts();
            var matches=new List<Job>();
            foreach(var j in snapshot)
            {
                var state=BoardStatus(j);
                counts.Add(state);
                if ((status==null || status=="all" || state==status) &&
                    (projectId == null || string.Equals(projectId, j.ProjectId, StringComparison.OrdinalIgnoreCase)) &&
                    (!stage.HasValue || stage.Value == j.Stage) &&
                    (string.IsNullOrEmpty(search) || j.Id.IndexOf(search!, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    j.Goal.IndexOf(search!, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    j.ProjectId.IndexOf(search!, StringComparison.OrdinalIgnoreCase) >= 0) &&
                    MatchesBoard(j,state,terms)) matches.Add(j);
            }
            return new JobPage { Total=matches.Count,AllTotal=snapshot.Length,Counts=counts,Compact=compact,Offset=offset,Limit=limit,
                Jobs=matches.OrderByDescending(j=>j.CreatedUtc).ThenBy(j=>j.Id,StringComparer.Ordinal).Skip(offset).Take(limit)
                    .Select(j=>compact?CompactJob(j):Clone(j)).ToArray() };
        }

        public Job? ClaimNext() => ClaimNext(1, null);

        public Job? ClaimNext(int maxParallel, Func<string,string?>? repositoryForProject, Func<Job,WorkflowAdmission>? workflowAdmission = null)
        {
            if (maxParallel < 1 || maxParallel > 4) throw new ArgumentOutOfRangeException(nameof(maxParallel));
            lock (gate)
            {
                CheckAlive();
                // A potentially surviving descendant parks all lanes until explicit retirement.
                if (jobs.Values.Any(j => j.Stage == Stage.Interrupted)) return null;
                var active = jobs.Values.Where(j => j.Lease != null).ToArray();
                if (active.Length >= maxParallel) return null;
                Job? next = null;
                foreach (var candidate in jobs.Values.Where(j => j.Stage == Stage.Plan || j.Stage == Stage.QaPlan || j.Stage == Stage.Develop || j.Stage == Stage.Test || j.Stage == Stage.Review)
                    .Where(j => active.All(a => !string.Equals(a.ProjectId, j.ProjectId, StringComparison.OrdinalIgnoreCase) &&
                        NonoverlappingRepositories(repositoryForProject?.Invoke(a.ProjectId), repositoryForProject?.Invoke(j.ProjectId))))
                    .OrderBy(j => j.CreatedUtc).ThenBy(j => j.Id, StringComparer.Ordinal))
                {
                    if (candidate.WorkflowOccurrenceId != null)
                    {
                        if (!TryWorkflowPrerequisites(candidate, out var dependencies, out _)) continue;
                        if (workflowAdmission == null) continue;
                        var admission = workflowAdmission(Clone(candidate));
                        if (!admission.Allowed) { admissionStatus[candidate.Id] = admission.Reason ?? "waitingIntegration"; continue; }
                        admissionStatus.Remove(candidate.Id);
                        next = Clone(candidate);
                        var integrated = dependencies.Where(d => d.Kind == WorkflowDependencyKind.RequiresIntegratedCandidate).Select(d => d.Job.CandidateSha!).Distinct(StringComparer.Ordinal).ToList();
                        if (candidate.Stage == Stage.Plan)
                        {
                            if (integrated.Count > 0 && !IsCommit(admission.RequiredBaseSha)) { next = null; continue; }
                            next.RequiredBaseSha = admission.RequiredBaseSha;
                            next.RequiredAncestorShas = integrated;
                        }
                    }
                    else next = Clone(candidate);
                    break;
                }
                if (next == null) return null;
                next.Lease = Guid.NewGuid().ToString("N");
                if (next.Stage == Stage.Develop) next.Attempts++;
                Save(next); return Clone(next);
            }
        }

        static bool NonoverlappingRepositories(string? left, string? right)
        {
            // Unverified aliases, missing paths and nested checkouts cannot share a lane.
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            var a = left!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var b = right!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return !a.StartsWith(b, StringComparison.OrdinalIgnoreCase) && !b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
        }


        public Job Finish(string id, string lease, StageResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Lease == null || !string.Equals(job.Lease, lease, StringComparison.Ordinal)) throw new InvalidOperationException("Stale execution lease.");
                // Exit is independently verified by the caller. If cancellation won,
                // atomically release this exact lease without publishing any late result.
                if (job.Stage == Stage.Cancelled)
                {
                    var cancelled = Clone(job);
                    cancelled.Lease = null;
                    Save(cancelled);
                    return Clone(cancelled);
                }
                var next = Clone(job);
                next.History.Add(new StageEvent { Stage = job.Stage, ExecutionId = lease, AtUtc = DateTimeOffset.UtcNow, Result = result });
                next.Lease = null;
                switch (job.Stage)
                {
                    case Stage.Plan:
                        next.Stage = result.Success ? (job.RequiresQaPlan ? Stage.QaPlan : Stage.Develop) : Stage.Failed;
                        break;
                    case Stage.QaPlan:
                        next.Stage = result.Success ? Stage.Develop : Stage.Failed;
                        break;
                    case Stage.Develop:
                        next.VerifiedSha = null;
                        if (result.Success && IsCommit(result.CandidateSha))
                        { next.CandidateSha = result.CandidateSha; next.Stage = Stage.Test; }
                        else next.Stage = Stage.Failed;
                        break;
                    case Stage.Test:
                        if (result.Success && IsCommit(job.CandidateSha) && job.CandidateSha == result.CandidateSha &&
                            result.ExitCode == 0 && result.Tests > 0 && result.FailedTests == 0 && result.SkippedTests == 0 &&
                            !string.IsNullOrWhiteSpace(result.EvidencePath) && TestEvidence.IsDigest(result.EvidenceSha256))
                        { next.VerifiedSha = result.CandidateSha; next.Stage = Stage.Review; }
                        else Repair(next);
                        break;
                    case Stage.Review:
                        if (result.Success && IsCommit(job.CandidateSha) && job.CandidateSha == job.VerifiedSha && job.VerifiedSha == result.CandidateSha)
                            next.Stage = Stage.AwaitingApproval;
                        else Repair(next);
                        break;
                    default: throw new InvalidOperationException("Stage cannot finish.");
                }
                Save(next); return Clone(next);
            }
        }

        static void Repair(Job next)
        {
            next.VerifiedSha = null;
            next.Stage = next.Attempts < MaxAttempts ? Stage.Develop : Stage.Failed;
        }

        public Job Approve(string id, string candidateSha)
        {
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Stage != Stage.AwaitingApproval || !IsCommit(candidateSha) || candidateSha != job.VerifiedSha || candidateSha != job.CandidateSha)
                    throw new InvalidOperationException("Approval requires the verified candidate revision.");
                var next = Clone(job); next.Stage = Stage.Approved; Save(next); return Clone(next);
            }
        }
        public Job Cancel(string id)
        {
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Stage == Stage.Approved || job.Stage == Stage.Failed || job.Stage == Stage.Cancelled || job.Stage == Stage.Interrupted)
                    throw new InvalidOperationException("Job is already terminal.");
                var next = Clone(job); RecordTermination(next, RunOutcome.Cancelled); next.Stage = Stage.Cancelled; next.VerifiedSha = null; Save(next); return Clone(next);
            }
        }
        public Job RetireInterrupted(string id, bool acknowledged)
        {
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Stage != Stage.Interrupted || !acknowledged)
                    throw new InvalidOperationException("Owner must verify interruption and confirm retirement.");
                var next = Clone(job);
                next.Stage = Stage.Cancelled;
                next.Lease = null;
                next.VerifiedSha = null;
                next.History.Add(new StageEvent { Stage = Stage.Interrupted, AtUtc = DateTimeOffset.UtcNow, Result = new StageResult { Detail = "Owner verified no child execution remains and retired the interrupted job; worktree preserved." } });
                Save(next); return Clone(next);
            }
        }
        public void ReleaseCancelled(string id, string lease)
        {
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Stage != Stage.Cancelled || job.Lease != lease) throw new InvalidOperationException("Not a cancelled owned lease.");
                var next = Clone(job); next.Lease = null; Save(next);
            }
        }
        /// <summary>Release an exact lease only after the caller proves no owned execution can remain.
        /// Infrastructure failures are terminal but unmeasured; no repair or replay is authorized.</summary>
        public void FailKnownStopped(string id, string lease, string detail)
        {
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Lease == null || !string.Equals(job.Lease, lease, StringComparison.Ordinal))
                    throw new InvalidOperationException("Stale execution lease.");
                var next = Clone(job);
                if (job.Stage == Stage.Cancelled)
                {
                    next.Lease = null;
                    Save(next);
                    return;
                }
                if (!PerformanceProjection.IsExecutionRole(job.Stage))
                    throw new InvalidOperationException("Stage cannot fail execution.");
                RecordTermination(next, RunOutcome.Unmeasured, detail);
                next.Stage = Stage.Failed;
                next.Lease = null;
                next.VerifiedSha = null;
                Save(next);
            }
        }
        public void Interrupt(string id, string lease, string detail)
        {
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Lease != lease) throw new InvalidOperationException("Stale lease.");
                var next = Clone(job);
                next.InterruptedStage = next.Stage;
                RecordTermination(next, RunOutcome.Interrupted, detail);
                next.Stage = Stage.Interrupted; next.Lease = null; next.VerifiedSha = null; Save(next);
            }
        }
        static void RecordTermination(Job job, RunOutcome outcome, string detail = "")
        {
            if (job.Lease == null || !PerformanceProjection.IsExecutionRole(job.Stage) ||
                job.History.Any(e => string.Equals(e.ExecutionId,job.Lease,StringComparison.OrdinalIgnoreCase))) return;
            job.History.Add(new StageEvent { ExecutionId=job.Lease,Stage=job.Stage,AtUtc=DateTimeOffset.UtcNow,
                Outcome=outcome,Result=new StageResult { Detail=detail } });
        }
        // One bounded (5,000 row) sample for the exact filter and committed generation.
        // No caching of returned mutable DTOs, no time rounding, and no old generation reuse.
        sealed class PerformanceCache
        {
            internal readonly (DateTimeOffset From,DateTimeOffset To,string? Project,Stage? Role,string? Model,RunProvenance? Provenance) Key;
            internal readonly (PerformanceRun[] Rows,int Matched,DateTimeOffset From,DateTimeOffset To) Sample;
            internal PerformanceCache((DateTimeOffset,DateTimeOffset,string?,Stage?,string?,RunProvenance?) key,
                (PerformanceRun[],int,DateTimeOffset,DateTimeOffset) sample) { Key=key; Sample=sample; }
        }
        PerformanceCache? performanceCache;
        static PerformanceQuery CaptureQuery(PerformanceQuery source)
        {
            var query=new PerformanceQuery { FromUtc=source.FromUtc,ToUtc=source.ToUtc,ProjectId=source.ProjectId,
                Role=source.Role,Model=source.Model,Provenance=source.Provenance,Offset=source.Offset,Limit=source.Limit };
            var bounds=query.Bounds();query.FromUtc=bounds.From;query.ToUtc=bounds.To;
            return query;
        }
        (PerformanceRun[] Rows,int Matched,DateTimeOffset From,DateTimeOffset To) GetSample(PerformanceQuery q)
        {
            var key=(q.FromUtc!.Value,q.ToUtc!.Value,q.ProjectId,q.Role,q.Model,q.Provenance);
            Job[] snapshot; long generation;
            lock(gate)
            {
                CheckAlive();
                if(performanceCache!=null && performanceCache.Key.Equals(key)) return performanceCache.Sample;
                snapshot=readSnapshot??(readSnapshot=jobs.Values.ToArray()); generation=readGeneration;
            }
            var sample=PerformanceProjection.Sample(snapshot,q);
            // The current request is linearized at capture. A newer committed state
            // prevents publication; it does not invalidate this already-started read.
            lock(gate)
            {
                if(!disposed && !faulted && readGeneration==generation)
                    performanceCache=new PerformanceCache(key,sample);
            }
            return sample;
        }
        public PerformanceRunsPage PerformanceRuns(PerformanceQuery query)
        {
            var captured=CaptureQuery(query);
            return PerformanceProjection.Runs(GetSample(captured),captured);
        }
        public PerformanceSummaryPage PerformanceSummary(PerformanceQuery query)
        {
            var captured=CaptureQuery(query);
            return PerformanceProjection.Summary(GetSample(captured),captured);
        }

        void Save(Job next)
        {
            next.UpdatedUtc = DateTimeOffset.UtcNow;
            // Publish in-memory state only after NexaDB's transaction commits.
            string payload = JsonSerializer.Serialize(next, Json);
            try { database.Save(next.Id, payload); } catch { faulted = true; throw; }
            jobs[next.Id] = Clone(next); InvalidateReads();
        }

        public void Dispose() { lock (gate) { if (!disposed) { disposed = true; owner.Dispose(); } } }
    }
    public sealed class JobPage
    {
        public int AllTotal { get; set; }
        public JobStatusCounts Counts { get; set; } = new JobStatusCounts();
        public bool Compact { get; set; }
        public int Total { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; }
        public Job[] Jobs { get; set; } = Array.Empty<Job>();
    }
    public sealed class JobStatusCounts
    {
        public int Queued {get;set;}
        public int Running {get;set;}
        public int Cancelling {get;set;}
        public int Approval {get;set;}
        public int Approved {get;set;}
        public int Failed {get;set;}
        public int Interrupted {get;set;}
        public int Cancelled {get;set;}
        internal void Add(string status)
        {
            switch(status){
                case "queued":Queued++;break;
                case "running":Running++;break;
                case "cancelling":Cancelling++;break;
                case "approval":Approval++;break;
                case "approved":Approved++;break;
                case "failed":Failed++;break;
                case "interrupted":Interrupted++;break;
                case "cancelled":Cancelled++;break;
                default:throw new InvalidOperationException("Invalid board state.");
            }
        }
    }
}





