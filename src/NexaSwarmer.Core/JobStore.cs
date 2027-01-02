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
    public sealed class JobStore : IDisposable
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
        readonly Dictionary<string, Job> jobs = new Dictionary<string, Job>(StringComparer.Ordinal);
        bool disposed;

        public JobStore(string directory)
        {
            root = Path.GetFullPath(directory);
            Directory.CreateDirectory(root);
            owner = new FileStream(Path.Combine(root, "store.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.job.json"))
                {
                    var job = JsonSerializer.Deserialize<Job>(File.ReadAllText(file), Json) ?? throw new InvalidDataException("Null job.");
                    ValidateId(job.Id);
                    if (job.SchemaVersion != 1 || !string.Equals(Path.GetFileName(file), job.Id + ".job.json", StringComparison.Ordinal) ||
                        !Enum.IsDefined(typeof(Stage), job.Stage)) throw new InvalidDataException("Invalid job schema or identity.");
                    jobs.Add(job.Id, job);
                }
                foreach (var job in jobs.Values.Where(j => j.Lease != null).ToArray())
                {
                    var next = Clone(job);
                    next.InterruptedStage = next.Stage;
                    next.Stage = Stage.Interrupted;
                    next.Lease = null;
                    next.VerifiedSha = null;
                    Save(next);
                }
            }
            catch { owner.Dispose(); throw; }
        }

        public static bool IsCommit(string? value) => value != null && Commit.IsMatch(value);
        static void ValidateId(string id)
        {
            if (id == null || !Identifier.IsMatch(id)) throw new ArgumentException("Invalid identifier.");
        }
        static Job Clone(Job j) => JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(j, Json), Json)!;
        void CheckAlive() { if (disposed) throw new ObjectDisposedException(nameof(JobStore)); }
        Job Lookup(string id)
        {
            CheckAlive(); ValidateId(id);
            if (!jobs.TryGetValue(id, out var job)) throw new KeyNotFoundException("Job not found.");
            return job;
        }
        public Job Create(string projectId, string goal, string? profileRevision = null, bool requiresQaPlan = false)
        {
            ValidateId(projectId);
            if (string.IsNullOrWhiteSpace(goal) || goal.Length > 16000) throw new ArgumentException("Goal is required (maximum 16000 chars).");
            lock (gate)
            {
                CheckAlive();
                var job = new Job { Id = Guid.NewGuid().ToString("N"), ProjectId = projectId, Goal = goal.Trim(), ProfileRevision = profileRevision, RequiresQaPlan = requiresQaPlan, Stage = Stage.Plan, CreatedUtc = DateTimeOffset.UtcNow };
                Save(job); return Clone(job);
            }
        }
        public Job Get(string id) { lock (gate) return Clone(Lookup(id)); }
        public IReadOnlyList<Job> List() { lock (gate) { CheckAlive(); return jobs.Values.OrderByDescending(j => j.CreatedUtc).Select(Clone).ToArray(); } }
        public Job? ClaimNext()
        {
            lock (gate)
            {
                CheckAlive();
                // First release is deliberately single-lane, including across projects.
                if (jobs.Values.Any(j => j.Lease != null || j.Stage == Stage.Interrupted)) return null;
                var job = jobs.Values.Where(j => j.Stage == Stage.Plan || j.Stage == Stage.QaPlan || j.Stage == Stage.Develop || j.Stage == Stage.Test || j.Stage == Stage.Review)
                    .OrderBy(j => j.CreatedUtc).FirstOrDefault();
                if (job == null) return null;
                var next = Clone(job);
                next.Lease = Guid.NewGuid().ToString("N");
                if (next.Stage == Stage.Develop) next.Attempts++;
                Save(next); return Clone(next);
            }
        }

        public Job Finish(string id, string lease, StageResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Stage == Stage.Cancelled || job.Lease == null || !string.Equals(job.Lease, lease, StringComparison.Ordinal)) throw new InvalidOperationException("Stale execution lease.");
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
                var next = Clone(job); next.Stage = Stage.Cancelled; next.VerifiedSha = null; Save(next); return Clone(next);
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
        public void Interrupt(string id, string lease, string detail)
        {
            lock (gate)
            {
                var job = Lookup(id);
                if (job.Lease != lease) throw new InvalidOperationException("Stale lease.");
                var next = Clone(job);
                next.InterruptedStage = next.Stage;
                next.History.Add(new StageEvent { Stage = next.Stage, AtUtc = DateTimeOffset.UtcNow, Result = new StageResult { Detail = detail } });
                next.Stage = Stage.Interrupted; next.Lease = null; next.VerifiedSha = null; Save(next);
            }
        }
        void Save(Job next)
        {
            next.UpdatedUtc = DateTimeOffset.UtcNow;
            string path = Path.Combine(root, next.Id + ".job.json");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            // Serialize before changing memory, flush to disk, then atomically publish.
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, Json); stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            jobs[next.Id] = Clone(next);
        }

        public void Dispose() { lock (gate) { if (!disposed) { disposed = true; owner.Dispose(); } } }
    }
}
