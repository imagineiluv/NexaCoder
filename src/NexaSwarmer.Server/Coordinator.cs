using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaSwarmer.Core;
using NexaCoder.Core.Config;
using System.Net.Http;
using System.Net.Http.Headers;
namespace NexaSwarmer.Server
{
    internal sealed partial class Coordinator
    {
        readonly JobStore store;
        readonly ProfileCatalog catalog;
        readonly object configurationGate = new object();
        readonly string directory;
        readonly string worker;
        public Coordinator(JobStore store, ProfileCatalog catalog, string directory, string worker)
        {
            this.store = store; this.catalog = catalog; this.directory = directory; this.worker = worker;
        }
        // Only identifiers are returned over API, never secrets or local repository paths.
        public string[] Projects => catalog.Read().Config.Projects.Where(p => p.AllowTrustedExecution).Select(p => p.Id).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        public ConfigSnapshot Config() => catalog.Read();
        public ConfigSnapshot UpdateConfig(ConfigSnapshot snapshot)
        {
            lock (configurationGate) return catalog.Save(snapshot.Revision, snapshot.Config, (before, after) =>
            {
                foreach (var job in store.List().Where(j => j.Lease != null || (j.Stage != Stage.Approved && j.Stage != Stage.Cancelled && j.Stage != Stage.Failed)))
                {
                    var old = before.Projects.FirstOrDefault(p => p.Id == job.ProjectId);
                    var next = after.Projects.FirstOrDefault(p => p.Id == job.ProjectId);
                    if ((old != null || next != null) && (old == null || next == null || old.Revision() != next.Revision()))
                        throw new InvalidOperationException("A pending job uses this configuration; finish or cancel it first.");
                }
            });
        }
        public Job Create(CreateJobRequest request)
        {
            lock (configurationGate)
            {
                var profile = catalog.Read().Config.Projects.FirstOrDefault(p => p.Id == request.ProjectId && p.AllowTrustedExecution) ?? throw new ArgumentException("Unknown or disabled owner-configured project.");
                profile.Validate();
                profile.ValidateTestProtection();
                if (profile.MissingCredentialRoles(Environment.GetEnvironmentVariable).Length != 0)
                    throw new ArgumentException("Configured role credential missing.");
                return store.Create(profile.Id, request.Goal, profile.Revision(), profile.EnableQaPlan, request.Provenance,
                    new[] { Stage.Plan, Stage.QaPlan, Stage.Develop, Stage.Review }.ToDictionary(role => role, role => profile.ModelFor(role).Model));
            }
        }
        string? ValidateTemplateProfile(WorkflowTemplate template)
        {
            try
            {
                var config=catalog.Read().Config;
                var profiles=new Dictionary<string,ProjectProfile>(StringComparer.Ordinal);
                foreach(var n in template.Nodes)
                {
                    var p=config.Projects.SingleOrDefault(x=>x.Id==n.ProjectId && x.AllowTrustedExecution);
                    if(p==null||p.Revision()!=n.ProfileRevision||p.EnableQaPlan!=n.RequiresQaPlan) return "Profile changed or disabled; approve a new template revision.";
                    p.Validate(); p.ValidateTestProtection();
                    if(p.MissingCredentialRoles(Environment.GetEnvironmentVariable).Length!=0) return "Profile credentials unavailable.";
                    if(CompanyPolicy.Current.RefuseRoot(p.Repository)!=null || !NexaCoder.Core.Files.PathUtil.IsSafePath(p.Repository) ||
                        !NexaCoder.Core.Files.PathUtil.IsSafePath(p.GitExecutable))return "Repository or Git executable policy refused.";
                    profiles[n.Id]=p;
                }
                foreach(var n in template.Nodes)
                    foreach(var edge in n.Dependencies.Where(e=>e.Kind==WorkflowDependencyKind.RequiresIntegratedCandidate))
                    {
                        var first=RepositoryLane.TryGetStandaloneKey(profiles[n.Id].Repository);
                        var second=RepositoryLane.TryGetStandaloneKey(profiles[edge.NodeId].Repository);
                        if(first==null||second==null||!string.Equals(first,second,StringComparison.OrdinalIgnoreCase))
                            return "Integrated dependency requires the same verified standalone repository.";
                    }
                return null;
            }
            catch(Exception e) when (e is IOException||e is ArgumentException||e is InvalidOperationException||e is UnauthorizedAccessException)
            { return "Template profile validation failed."; }
        }
        void RequireTemplate(WorkflowTemplate template)
        { var problem=ValidateTemplateProfile(template);if(problem!=null)throw new InvalidOperationException(problem); }
        public WorkflowTemplate SaveTemplate(SaveWorkflowTemplateRequest request)
        {
            lock(configurationGate)
            {
                if(request?.Nodes==null || request.Nodes.Any(n=>n==null))throw new ArgumentException("Nodes are required.");
                // Pin owner-configured profiles, not revisions posted by a client or generated by a model.
                var snapshot=catalog.Read();
                if(request.ExpectedConfigRevision!=null && request.ExpectedConfigRevision!=snapshot.Revision)throw new InvalidOperationException("Configuration changed after proposal review.");
                var config=snapshot.Config;
                foreach(var n in request.Nodes)
                {
                    var p=config.Projects.SingleOrDefault(x=>x.Id==n.ProjectId && x.AllowTrustedExecution)??throw new ArgumentException("Unknown or disabled project.");
                    n.ProfileRevision=p.Revision(); n.RequiresQaPlan=p.EnableQaPlan; n.ConfiguredModels=new[]{Stage.Plan,Stage.QaPlan,Stage.Develop,Stage.Review}.ToDictionary(role=>role,role=>p.ModelFor(role).Model);
                }
                JobStore.ValidateWorkflowDraft(request);
                RequireTemplate(new WorkflowTemplate{Nodes=request.Nodes});
                return store.SaveTemplate(request);
            }
        }
        public IReadOnlyList<WorkflowTemplate> Templates()=>store.Templates();
        public WorkflowOccurrence RunTemplate(RunWorkflowTemplateRequest request)
        {
            lock(configurationGate) { var existing=store.FindManualOccurrence(request); if(existing!=null)return existing; RequireTemplate(store.Template(request.TemplateId,request.Revision));return store.RunTemplate(request); }
        }
        public WorkflowSchedule CreateSchedule(CreateWorkflowScheduleRequest request)
        {
            lock(configurationGate) { RequireTemplate(store.Template(request.TemplateId,request.Revision));return store.CreateSchedule(request); }
        }
        public IReadOnlyList<WorkflowSchedule> Schedules()=>store.Schedules();
        public WorkflowSchedule SetScheduleEnabled(string id,SetWorkflowScheduleEnabledRequest request)
        {
            lock(configurationGate)
            {
                if(request.Enabled)
                {
                    var schedule=store.Schedules().SingleOrDefault(s=>s.Id==id)??throw new KeyNotFoundException("Schedule not found.");
                    RequireTemplate(store.Template(schedule.TemplateId,schedule.TemplateRevision));
                }
                return store.SetScheduleEnabled(id,request);
            }
        }
        public WorkflowOccurrence Occurrence(string id)=>store.Occurrence(id);
        public IReadOnlyList<WorkflowOccurrence> Occurrences()=>store.Occurrences();

        // Positive proofs are never cached; a negative integration proof can be
        // retried after five seconds rather than launching Git every scheduler tick.
        readonly Dictionary<string,DateTimeOffset> dependencyRetryAt=new Dictionary<string,DateTimeOffset>(StringComparer.Ordinal);
        WorkflowAdmission AdmitWorkflowJob(Job job)
        {
            WorkflowAdmission Denied(string reason) => new WorkflowAdmission { Reason=reason };
            if(dependencyRetryAt.TryGetValue(job.Id,out var until) && until>DateTimeOffset.UtcNow)return Denied("waitingIntegration");
            try
            {
                var o=store.Occurrence(job.WorkflowOccurrenceId!);
                var template=store.Template(o.TemplateId,o.TemplateRevision);
                if(ValidateTemplateProfile(template)!=null)return Denied("profileBlocked");
                var deps=store.WorkflowPrerequisites(job.Id);
                if(deps.Any(d=>!VerifyJobEvidence(d.Job)))return Denied("evidenceBlocked");
                var ancestor=deps.Where(d=>d.Kind==WorkflowDependencyKind.RequiresIntegratedCandidate).Select(d=>d.Job.CandidateSha!).Distinct(StringComparer.Ordinal).ToArray();
                if(ancestor.Length==0 || job.Stage!=Stage.Plan)return new WorkflowAdmission{Allowed=true};
                var profile=catalog.Read().Config.Projects.Single(p=>p.Id==job.ProjectId);
                var cfg=NexaConfig.Load(profile.Repository);
                if(cfg.RequireOsIsolation || !CompanyPolicy.Current.AllowsAutoApprove)return Denied("policyBlocked");
                var permissions=new NexaCoder.Core.Permissions.PermissionEngine(cfg.Permissions,null,false,
                    new Dictionary<string,NexaCoder.Core.Permissions.PermissionEffect>{{"command",NexaCoder.Core.Permissions.PermissionEffect.Allow}},
                    cfg.RequireOsIsolation,cfg.OwnerConfigPaths){Root=profile.Repository};
                void Check(params string[] args)
                {
                    var fixedArgs=new[]{"-c","core.hooksPath=NUL","-c","core.fsmonitor=false","-c","core.quotePath=false","-c","diff.external="};
                    var line=Quote(profile.GitExecutable)+" "+string.Join(" ",fixedArgs.Concat(args).Select(Quote));
                    var decision=permissions.RequestAsync(new NexaCoder.Core.Permissions.PermissionRequest("command",line,"Read-only integrated dependency proof",null){Scope=profile.Repository},CancellationToken.None).GetAwaiter().GetResult();
                    if(!decision.Allowed)throw new InvalidOperationException("Git dependency proof denied by owner policy.");
                }
                Check("--no-replace-objects","rev-parse","--show-toplevel");
                Check("--no-replace-objects","rev-parse","HEAD^{commit}");
                // The actual SHA is pinned by the proof and verified again by the Worker.
                string head=ReleasePreparation.VerifyIntegratedBase(profile,ancestor,(sha,baseSha)=>Check("--no-replace-objects","merge-base","--is-ancestor",sha,baseSha));
                dependencyRetryAt.Remove(job.Id);
                return new WorkflowAdmission{Allowed=true,RequiredBaseSha=head};
            }
            catch(Exception e) when(e is IOException||e is ArgumentException||e is InvalidOperationException||e is UnauthorizedAccessException)
            {
                dependencyRetryAt[job.Id]=DateTimeOffset.UtcNow.AddSeconds(5);
                return Denied("waitingIntegration");
            }
        }


        public async Task<ModelProbeResult> ProbeModel(ModelProbeRequest request)
        {
            RoleModel model;
            lock (configurationGate)
            {
                var snapshot = catalog.Read();
                if (snapshot.Revision != request.Revision) throw new InvalidOperationException("Configuration changed.");
                var profile = snapshot.Config.Projects.SingleOrDefault(p => p.Id == request.ProjectId) ?? throw new ArgumentException("Unknown project.");
                profile.ValidateDefinition();
                model = profile.ModelFor(request.Role);
            }
            var uri = new Uri(model.Endpoint.TrimEnd('/') + "/models");
            if ((uri.Scheme != "https" && !uri.IsLoopback) || CompanyPolicy.Current.RefuseLlm(new Uri(model.Endpoint)) != null || CompanyPolicy.Current.RefuseLlm(uri) != null)
                return new ModelProbeResult { Status = "policyDenied" };
            var key = string.IsNullOrEmpty(model.ApiKeyEnvironment) ? null : Environment.GetEnvironmentVariable(model.ApiKeyEnvironment);
            if (!string.IsNullOrEmpty(model.ApiKeyEnvironment) && string.IsNullOrWhiteSpace(key))
                return new ModelProbeResult { Status = "missingCredential" };
            try
            {
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                { MaxResponseContentBufferSize = 1024 * 1024, Timeout = TimeSpan.FromSeconds(3) };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                if (key != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var response = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeout.Token);
                var code = (int)response.StatusCode;
                if (code == 401 || code == 403) return new ModelProbeResult { Status = "authenticationRejected", HttpStatus = code };
                if (!response.IsSuccessStatusCode) return new ModelProbeResult { Status = "unverified", HttpStatus = code };
                // ResponseContentRead applies the bounded buffer and timeout to the complete response.
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                bool found = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array &&
                    data.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("id", out var id) &&
                        id.ValueKind == JsonValueKind.String && id.GetString() == model.Model);
                return new ModelProbeResult { Status = found ? "listed" : "notListed", HttpStatus = code };
            }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is IOException || e is JsonException || e is FormatException || e is InvalidOperationException)
            { return new ModelProbeResult { Status = "unverified" }; }
        }
        public StageProgress? Progress(string id) => StageProgress.TryRead(Path.Combine(directory, "runs"), store.Get(id));
        public Job Approve(string id, string candidateSha)
        {
            var job = store.Get(id);
            if (job.Stage != Stage.AwaitingApproval || job.VerifiedSha != candidateSha || job.CandidateSha != candidateSha)
                throw new InvalidOperationException("Approval needs the exact verified candidate.");
            if (!VerifyJobEvidence(job))
                throw new InvalidOperationException("QA evidence is missing, obsolete or changed; approval refused.");
            return store.Approve(id, candidateSha);
        }
        static string? Baseline(Job job) => job.History.FirstOrDefault(h => h.Stage == Stage.Plan && h.Result.Success)?.Result.CandidateSha;
        internal bool VerifyJobEvidence(Job job)
        {
            try
            {
                var profile = catalog.Read().Config.Projects.Single(p => p.Id == job.ProjectId);
                if (profile.Revision() != job.ProfileRevision) return false;
                var evidence = job.History.LastOrDefault(h => h.Stage == Stage.Test && h.Result.Success && h.Result.CandidateSha == job.CandidateSha);
                return evidence != null && evidence.ExecutionId != null && Guid.TryParseExact(evidence.ExecutionId, "N", out _) &&
                    TestEvidence.VerifyManifest(evidence.Result, Path.Combine(directory, "runs", job.Id, evidence.ExecutionId, "qa-evidence.json"),
                        TestEvidence.ResolveLanes(profile, profile.Repository), Baseline(job));
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is InvalidOperationException || e is UnauthorizedAccessException) { return false; }
        }
        public ReleaseManifest PrepareRelease(string id, PrepareReleaseRequest request)
        {
            lock (configurationGate)
            {
                var job = store.Get(id);
                var profile = catalog.Read().Config.Projects.SingleOrDefault(p => p.Id == job.ProjectId && p.AllowTrustedExecution)
                    ?? throw new InvalidOperationException("Project is no longer authorized.");
                profile.Validate();
                if (CompanyPolicy.Current.RefuseRoot(profile.Repository) != null ||
                    !NexaCoder.Core.Files.PathUtil.IsSafePath(profile.Repository) ||
                    !NexaCoder.Core.Files.PathUtil.IsSafePath(profile.GitExecutable))
                    throw new InvalidOperationException("Owner policy refused release preparation.");
                return new ReleasePreparation(directory).Prepare(job, profile, request, VerifyJobEvidence);
            }
        }

        public Job RetireInterrupted(string id, bool acknowledged)
        {
            if (!acknowledged || store.Get(id).Stage != Stage.Interrupted) throw new InvalidOperationException("Retirement requires explicit inspection.");
            string runs = Path.Combine(directory, "runs", id);
            if (Directory.Exists(runs))
            {
                foreach (var marker in Directory.EnumerateFiles(runs, "worker.pid", SearchOption.AllDirectories))
                {
                    var fields = File.ReadAllText(marker).Split('|');
                    if (fields.Length != 2 || !int.TryParse(fields[0], out var pid) || !DateTime.TryParse(fields[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var started))
                        throw new InvalidOperationException("Unverifiable worker marker.");
                    try
                    {
                        using var workerProcess = Process.GetProcessById(pid);
                        if (!workerProcess.HasExited && workerProcess.StartTime.ToUniversalTime() == started.ToUniversalTime())
                            throw new InvalidOperationException("Owned worker still running.");
                    }
                    catch (ArgumentException) { /* recorded PID no longer exists */ }
                }
            }
            // A dead marker alone does not prove subprocesses exited. The explicit operator acknowledgment is required.
            return store.RetireInterrupted(id, acknowledged);
        }
        static string Quote(string value)
        {
            var b = new StringBuilder("\""); int n = 0;
            foreach (char c in value) { if (c == '\\') { n++; continue; } b.Append('\\', c == '"' ? n * 2 + 1 : n).Append(c); n = 0; }
            return b.Append('\\', n * 2).Append('"').ToString();
        }
        public async Task LoopAsync(CancellationToken stop)
        {
            var running = new List<Task>();
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    foreach (var completed in running.Where(t => t.IsCompleted).ToArray())
                    { await completed; running.Remove(completed); }
                    Job? claim;
                    lock (configurationGate)
                    {
                        var config = catalog.Read().Config;
                        string? Key(string id)
                        {
                            var profile = config.Projects.FirstOrDefault(p => p.Id == id);
                            return profile == null ? null : RepositoryLane.TryGetStandaloneKey(profile.Repository);
                        }
                        store.MaterializeDue(DateTimeOffset.UtcNow, ValidateTemplateProfile);
                        claim = store.ClaimNext(config.MaxParallelJobs, Key, AdmitWorkflowJob);
                    }
                    if (claim != null) running.Add(ExecuteClaimAsync(claim));
                    else await Task.Delay(250, stop);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(running); }
        }

        async Task ExecuteClaimAsync(Job claim)
        {
                StageResult result;
                bool launchAttempted = false, ownershipUncertain = false;
                try
                {
                    var config = catalog.Read().Config;
                    var p = config.Projects.FirstOrDefault(x => x.Id == claim.ProjectId && x.AllowTrustedExecution);
                    if (p == null || claim.ProfileRevision != p.Revision())
                        throw new InvalidOperationException("Project profile changed; review required.");
                    var run = Path.Combine(directory, "runs", claim.Id, claim.Lease!);
                    if (Directory.Exists(run)) throw new IOException("Run already exists.");
                    Directory.CreateDirectory(run);
                    var input = Path.Combine(run, "request.json"); var output = Path.Combine(run, "result.json");
                    File.WriteAllText(input, JsonSerializer.Serialize(new WorkerRequest { Job = claim, Profile = p, RunDirectory = run }, JobStore.Json));
                    // The only model credential supplied is the selected role's value. The
                    // worker removes it before launching any Git/test process.
                    var selectedKey = ProjectProfile.IsModelRole(claim.Stage) ? p.ModelFor(claim.Stage).ApiKeyEnvironment : null;
                    var environment = OwnedProcess.RestrictedEnvironment(config.Projects.SelectMany(x => x.SecretReferences()));
                    if (!string.IsNullOrEmpty(selectedKey))
                    {
                        if (OwnedProcess.IsReservedEnvironmentName(selectedKey!)) throw new InvalidOperationException("Credential reference conflicts with a runtime variable.");
                        var value = Environment.GetEnvironmentVariable(selectedKey);
                        if (string.IsNullOrEmpty(value)) throw new InvalidOperationException("Selected role credential is unavailable.");
                        environment[selectedKey!] = value;
                    }
                    // A launch exception alone is not proof that no process survives.
                    launchAttempted = ownershipUncertain = true;
                    using var owner = OwnedProcess.Start(worker, new[] { input, output }, run, environment, false, process =>
                        File.WriteAllText(Path.Combine(run, "worker.pid"), process.Id + "|" + process.StartTime.ToUniversalTime().ToString("o")));
                    var process = owner.Process;
                    // An active stage is not killed/replayed by a simple UI cancel. It finishes or parks as uncertain.
                    var deadline = Stopwatch.StartNew();
                    while (!process.HasExited)
                    {
                        if (deadline.Elapsed.TotalSeconds > p.StageTimeoutSeconds + 15)
                        {
                            owner.StopAndWait(TimeSpan.FromSeconds(3));
                            ownershipUncertain = false;
                            throw new OperationCanceledException("Worker exceeded hard deadline; owned process tree stopped. Inspect worktree before retirement.");
                        }
                        // A graceful shutdown waits for the owned worker, maintaining the lease.
                        await Task.Delay(250);
                    }
                    owner.StopAndWait(TimeSpan.FromSeconds(3));
                    ownershipUncertain = false;
                    if (process.ExitCode != 0 || !File.Exists(output)) throw new IOException("Worker exit/result not verified; inspect execution before retry.");
                    result = ReadWorkerResult(output, claim);
                    if (claim.Stage == Stage.Test && result.Success)
                    {
                        string expected = Path.Combine(run, "qa-evidence.json");
                        if (!TestEvidence.VerifyManifest(result, expected, TestEvidence.ResolveLanes(p, p.Repository), Baseline(claim)))
                            throw new IOException("QA evidence mismatch.");
                    }
                }
                catch (Exception e) when (!ownershipUncertain && IsKnownInfrastructureFailure(e))
                {
                    // No launch happened, or the full owned tree was positively verified stopped.
                    // No model outcome can be inferred from an invalid or unavailable receipt.
                    store.FailKnownStopped(claim.Id, claim.Lease!, (launchAttempted ? "Execution failed after verified stop: " :
                        "Execution failed before launch: ") + e.GetType().Name);
                    return;
                }
                catch (Exception e)
                {
                    // Uncertain ownership or unexpected faults park scheduling for operator inspection.
                    store.Interrupt(claim.Id, claim.Lease!, "Execution parked: " + e.GetType().Name);
                    return;
                }
                // Persistence errors are not execution failures. Let them fault the scheduler;
                // the store may no longer have authority to publish or release any lease.
                store.Finish(claim.Id, claim.Lease!, result);

        }

        static bool IsKnownInfrastructureFailure(Exception e) =>
            e is IOException || e is JsonException || e is ArgumentException ||
            e is InvalidOperationException || e is UnauthorizedAccessException ||
            e is OperationCanceledException || e is System.ComponentModel.Win32Exception ||
            e is NotSupportedException;

        static StageResult ReadWorkerResult(string output, Job claim)
        {
            using var stream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 64L * 1024 * 1024) throw new IOException("Stage result exceeds bound.");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Stage result must be an object.");
            var flags = root.EnumerateObject().Where(p => string.Equals(p.Name, "success", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (flags.Length != 1 || (flags[0].Value.ValueKind != JsonValueKind.True && flags[0].Value.ValueKind != JsonValueKind.False))
                throw new JsonException("Stage result requires an explicit success flag.");
            var result = JsonSerializer.Deserialize<StageResult>(root.GetRawText(), JobStore.Json) ?? throw new JsonException("Missing stage result.");
            if (result.Success && !JobStore.IsCommit(result.CandidateSha))
                throw new IOException("Successful stage result requires a candidate revision.");
            if ((claim.Stage == Stage.Test || claim.Stage == Stage.Review) &&
                (!JobStore.IsCommit(claim.CandidateSha) || result.CandidateSha != claim.CandidateSha))
                throw new IOException("Stage result candidate does not match the claimed revision.");
            return result;
        }
    }
}



