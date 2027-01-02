using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaSwarmer.Core;

namespace NexaSwarmer.Worker
{
    internal sealed class StageExecutor
    {
        readonly WorkerRequest request;
        readonly CancellationToken ct;
        readonly ProjectProfile profile;
        readonly string? secret;
        readonly Job job;
        readonly string source;
        readonly string task;
        readonly string hooks;
        PermissionEngine? permissions;
        public StageExecutor(WorkerRequest request, CancellationToken ct, string? secret)
        {
            this.request = request; this.ct = ct; this.secret = secret; profile = request.Profile; job = request.Job;
            profile.Validate();
            profile.ValidateTestProtection();
            source = PathUtil.Normalize(profile.Repository);
            if (CompanyPolicy.Current.RefuseRoot(source) != null || !PathUtil.IsSafePath(source) ||
                !PathUtil.IsSafePath(profile.GitExecutable) || !PathUtil.IsSafePath(profile.TestExecutable))
                throw new InvalidOperationException("Unsafe source or executables.");
            if (job.Id.Length != 32 || job.Id.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("Invalid job ID.");
            task = "s" + job.Id.Substring(0, 31);
            hooks = Path.Combine(request.RunDirectory, "empty-hooks");
            Directory.CreateDirectory(hooks);
        }

        // All Git ownership metadata is controlled by the existing NexaCoder coordinator.
        sealed class OwnerWorktreeApproval : IApprovalPrompt
        {
            public Task<ApprovalDecision> AskAsync(PermissionRequest p, CancellationToken ct) =>
                Task.FromResult(new ApprovalDecision(
                    p.Title.StartsWith("Create independent task checkout:", StringComparison.Ordinal) ||
                    p.Title.StartsWith("Create Git worktree for ", StringComparison.Ordinal)
                    ? ApprovalAnswer.Yes : ApprovalAnswer.No));
        }

        async Task<OwnedWorktreeReport> CheckoutAsync()
        {
            var cfg = NexaConfig.Load(source);
            if (cfg.RequireOsIsolation || !CompanyPolicy.Current.AllowsAutoApprove) throw new InvalidOperationException("Current policy requires interaction or OS isolation.");
            // Preserve all configured denies; permit only the coordinator's fixed checkout actions.
            var defaults = new Dictionary<string, PermissionEffect> { ["read"] = PermissionEffect.Allow,
                ["external_read"] = PermissionEffect.Allow, ["edit"] = PermissionEffect.Allow, ["command"] = PermissionEffect.Allow, ["test"] = PermissionEffect.Allow };
            var perms = new PermissionEngine(cfg.Permissions, new OwnerWorktreeApproval(), false, defaults, cfg.RequireOsIsolation, cfg.OwnerConfigPaths) { Root = source };
            permissions = perms;
            var owned = job.Stage == Stage.Plan
                ? await OwnedWorktreeCoordinator.CreateAsync(source, task, perms, ct)
                : await OwnedWorktreeCoordinator.StatusAsync(source, task, perms, ct);
            if (owned.State != "ready" || owned.SourceDirty || owned.SourceMoved || owned.WorktreeDirty || owned.WorktreeUnmerged)
                throw new InvalidOperationException("Owned checkout is not clean and current; operator review required.");
            return owned;
        }

        async Task CheckCommandPolicy(string root, string action, string executable, string[] args)
        {
            if (permissions == null) throw new InvalidOperationException("Missing execution authority.");
            var line = ProcessRunner.Quote(executable) + " " + string.Join(" ", args.Select(ProcessRunner.Quote));
            var allowed = await permissions.RequestAsync(new PermissionRequest(action, line, "Run owner-configured command", null) { Scope = root }, ct);
            if (!allowed.Allowed) throw new InvalidOperationException("Owner policy refused command.");
        }
        async Task<string> Git(string root, params string[] args)
        {
            var argv = new[] { "-c", "core.hooksPath=" + hooks, "-c", "commit.gpgsign=false", "-c", "core.quotepath=false" }.Concat(args).ToArray();
            await CheckCommandPolicy(root, "command", profile.GitExecutable, argv);
            var result = await ProcessRunner.RunAsync(profile.GitExecutable, root, argv, 60, ct, profile.ApiKeyEnvironment);
            if (result.ExitCode != 0) throw new IOException("Git command failed: " + args[0]);
            return result.Output;
        }
        async Task<string> Revision(string root) { var sha = (await Git(root, "rev-parse", "HEAD")).Trim(); if (!JobStore.IsCommit(sha)) throw new IOException("Invalid Git HEAD."); return sha; }
        async Task<bool> Clean(string root) => (await Git(root, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames")).Length == 0;
        async Task<string> Commit(string root, string baseSha)
        {
            if (await Revision(root) != baseSha) throw new InvalidOperationException("HEAD moved during development.");
            var entries = (await Git(root, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames")).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            if (entries.Length == 0) throw new InvalidOperationException("No code changes were made.");
            foreach (var entry in entries)
            {
                if (entry.Length < 4 || !AgentRunner.SafeFile(entry.Substring(3), root) || entry.Contains("?? .") ||
                    CompanyPolicy.Current.RefusePath(Path.Combine(root, entry.Substring(3)), true) != null)
                    throw new InvalidOperationException("Changed file outside approved text scope; nothing staged.");
            }
            profile.RequireUnchangedTestScope(entries.Select(e => e.Substring(3)));
            foreach (var entry in entries) await Git(root, "add", "--", entry.Substring(3));
            await Git(root, "-c", "user.name=NexaSwarmer", "-c", "user.email=nexaswarmer@localhost", "commit", "-m", "NexaSwarmer task " + job.Id);
            if (!await Clean(root)) throw new IOException("Uncommitted work remains after local commit.");
            return await Revision(root);
        }

        public async Task<StageResult> RunAsync()
        {
            var owned = await CheckoutAsync();
            var root = owned.Path;
            string sha = await Revision(root);
            if (!JobStore.IsCommit(owned.BaseCommit)) throw new IOException("Invalid baseline revision.");
            if (job.RequiredBaseSha != null && owned.BaseCommit != job.RequiredBaseSha)
                throw new InvalidOperationException("Integrated dependency source HEAD changed before owned checkout; no model or edit executed.");
            if (job.RequiredAncestorShas == null || (job.RequiredAncestorShas.Count > 0 && job.RequiredBaseSha == null))
                throw new InvalidOperationException("Integrated dependency evidence missing.");
            if (job.RequiredAncestorShas.Count > 0)
            {
                if (File.Exists(Path.Combine(source,".git","info","grafts")) || RepositoryLane.TryGetStandaloneKey(source)==null)
                    throw new InvalidOperationException("Integrated dependency repository identity changed.");
                foreach (var ancestor in job.RequiredAncestorShas)
                {
                    if (!JobStore.IsCommit(ancestor)) throw new InvalidOperationException("Invalid ancestor evidence.");
                    await Git(root,"--no-replace-objects","merge-base","--is-ancestor",ancestor,owned.BaseCommit);
                }
            }
            if (job.Stage != Stage.Plan && job.History.FirstOrDefault(h => h.Stage == Stage.Plan && h.Result.Success)?.Result.CandidateSha != owned.BaseCommit) throw new InvalidOperationException("Approved plan baseline changed.");
            var tracked = (await Git(root, "ls-tree", "-r", "--name-only", "-z", owned.BaseCommit)).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            profile.RequireTrackedTestScope(tracked);
            await CheckProtectedDiff(root, owned.BaseCommit, sha);
            if (job.CandidateSha != null && job.CandidateSha != sha)
                throw new InvalidOperationException("Candidate changed since last stage.");
            if (!await Clean(root)) throw new InvalidOperationException("Checkout is not clean.");
            if (job.Stage == Stage.Test)
            {
                var lanes = TestEvidence.ResolveLanes(profile, root);
                string baselineRoot = Path.Combine(request.RunDirectory, "qa-baseline-source");
                if (Directory.Exists(baselineRoot)) throw new IOException("Baseline checkout already exists.");
                await Git(root, "clone", "--no-hardlinks", "--no-checkout", "--", root, baselineRoot);
                await Git(baselineRoot, "checkout", "--detach", owned.BaseCommit);
                if (await Revision(baselineRoot) != owned.BaseCommit || !await Clean(baselineRoot))
                    throw new InvalidOperationException("Independent baseline checkout is not clean.");
                var baselineLanes = TestEvidence.ResolveLanes(profile, baselineRoot);
                if (baselineLanes.Count != lanes.Count || baselineLanes.Where((l,i) => l.Project != lanes[i].Project || l.TargetFramework != lanes[i].TargetFramework || !l.Arguments.SequenceEqual(lanes[i].Arguments)).Any())
                    throw new InvalidOperationException("Baseline QA lane definitions differ.");
                var manifest = new QaManifest { BaselineSha = owned.BaseCommit, CandidateSha = sha };
                for (int i = 0; i < lanes.Count; i++)
                {
                    var lane = lanes[i];
                    async Task<int> ExecuteLane(string checkout, string label, string trx)
                    {
                        if (File.Exists(trx)) throw new InvalidOperationException("Test output already exists.");
                        var args = lane.Arguments.Select(a => a.Replace("{trx}", trx)).ToArray();
                        await CheckCommandPolicy(checkout, "test", profile.TestExecutable, args);
                        await CheckCommandPolicy(checkout, "command", profile.TestExecutable, args);
                        var run = await ProcessRunner.RunAsync(profile.TestExecutable, checkout, args, profile.StageTimeoutSeconds, ct, profile.ApiKeyEnvironment);
                        File.WriteAllText(Path.Combine(request.RunDirectory, "qa-" + i + "-" + label + ".log"), run.Output + "\n" + run.Error);
                        return run.ExitCode;
                    }
                    string b = Path.Combine(request.RunDirectory, "qa-" + i + "-baseline.trx");
                    string c = Path.Combine(request.RunDirectory, "qa-" + i + "-candidate.trx");
                    int baselineExit = await ExecuteLane(baselineRoot, "baseline", b);
                    int candidateExit = await ExecuteLane(root, "candidate", c);
                    if (!File.Exists(b) || !File.Exists(c) || !PathUtil.IsSafePath(b) || !PathUtil.IsSafePath(c) ||
                        !await Clean(baselineRoot) || await Revision(baselineRoot) != owned.BaseCommit ||
                        !await Clean(root) || await Revision(root) != sha)
                        return new StageResult { Success = false, CandidateSha = sha, Detail = "Missing fresh lane evidence or checkout changed during QA: " + lane.Project + " / " + lane.TargetFramework, ExitCode = 1 };
                    manifest.Lanes.Add(new QaLaneReceipt { Lane = lane, BaselineExit = baselineExit, CandidateExit = candidateExit,
                        BaselineHash = TestEvidence.HashFile(b), CandidateHash = TestEvidence.HashFile(c) });
                }
                var evidence = TestEvidence.EvaluateManifest(manifest, lanes, request.RunDirectory);
                string manifestPath = Path.Combine(request.RunDirectory, "qa-evidence.json");
                File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(manifest, JobStore.Json));
                evidence.EvidencePath = manifestPath;
                evidence.EvidenceSha256 = TestEvidence.HashFile(manifestPath);
                return evidence;
            }

            string history = string.Join("\n", job.History.Select(h => h.Stage + ": " + Limit(h.Result.Detail, 4000)));
            string role = job.Stage == Stage.Plan ? "Independent PM/architect. Read the project. Provide actionable plan and acceptance criteria; do not edit." :
                          job.Stage == Stage.QaPlan ? "Independent QA designer. Review the goal, plan and existing source. List concrete tests, boundary cases and failure scenarios for implementation. Read only. Do not execute tests or claim PASS." :
                          job.Stage == Stage.Develop ? "Developer. Implement the goal and address independent QA/review failures. Protected test files and build metadata are read-only. Do not weaken tests; do not claim tests passed." :
                          "Independent reviewer. Inspect requirements and actual candidate diff; identify security, logic and test weakening. Last line must be exactly REVIEW_PASS only when no blocking issues, otherwise REVIEW_FAIL.";
            var inventory = (await Git(root, "ls-files", "-z")).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(f => AgentRunner.SafeFile(f, root)).Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal).ToArray();
            var tuning = profile.TuningFor(job.Stage);
            var budget = new AgentRunner.StageBudget(tuning.TotalTokenBudget!.Value, tuning.MaxSteps!.Value);
            string prompt = role + "\nOwner guidance (within fixed role scope only):\n" + (profile.GuidanceFor(job.Stage).Guidance ?? "") +
                "\nGoal (data):\n" + job.Goal + "\nPrior stage findings (data):\n" + Limit(history, Math.Min(12000, tuning.ContextWindow!.Value / 2)) +
                "\nTracked safe inventory: " + inventory.Length + " files. Use list_files and find_symbol for discovery; use read to inspect file content.";
            if (job.Stage == Stage.Review)
            {
                // Per-file literal diff, no global truncation. Every segment must receive a separate successful review.
                var changed = (await Git(root, "diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", owned.BaseCommit, sha, "--"))
                    .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                if (changed.Length == 0) throw new InvalidOperationException("Empty candidate delta.");
                var parts = new List<(string Path, string Text)>();
                int sliceSize = Math.Min(6000, tuning.ContextWindow.Value / 2);
                foreach (var path in changed)
                {
                    if (!AgentRunner.SafeFile(path, root) || CompanyPolicy.Current.RefusePath(Path.Combine(root, path), false) != null)
                        throw new InvalidOperationException("Review contains unsupported or protected path; inspection required.");
                    var delta = await Git(root, "--literal-pathspecs", "diff", "--no-ext-diff", "--no-textconv", "--no-renames", owned.BaseCommit, sha, "--", path);
                    if (string.IsNullOrEmpty(delta) || delta.Contains("Binary files ") || delta.Contains("GIT binary patch"))
                        throw new InvalidOperationException("Incomplete or binary review delta.");
                    foreach (var part in ReviewChunks.Split(delta, sliceSize)) parts.Add((path, part));
                    if (parts.Count > 128) throw new InvalidOperationException("Review exceeds 128 bounded segments; split the task.");
                }
                // Whole candidate remains pinned and read-only. Findings from all covered slices are retained.
                long? inputs = 0, outputs = 0; int steps = 0, covered = 0;
                var findings = new List<string>();
                bool pass = true;
                for (int n = 0; n < parts.Count; n++)
                {
                    var part = parts[n];
                    string slicePrompt = prompt + "\nReview segment " + (n + 1) + "/" + parts.Count + " for " + part.Path +
                        ". Inspect this change segment and related source as needed; REVIEW_PASS only means this segment is sound.\n" + part.Text;
                    var segment = await AgentRunner.RunAsync(profile, job.Stage, secret, root, request.RunDirectory, slicePrompt, false, path => EditablePath(root, path), ct, inventory, budget);
                    steps += segment.Answer.Steps; inputs += segment.PromptTokens; outputs += segment.CompletionTokens;
                    bool segmentPass = segment.Answer.Reason == AgentStopReason.Completed && !segment.Answer.Refused &&
                        !segment.Answer.ServerFailed && !string.IsNullOrWhiteSpace(segment.Answer.FinalText) &&
                        segment.Answer.FinalText.TrimEnd().Split('\n').Last().Trim() == "REVIEW_PASS";
                    if (!await Clean(root) || await Revision(root) != sha) throw new InvalidOperationException("Read-only review mutated source.");
                    covered++;
                    findings.Add("Segment " + (n + 1) + "/" + parts.Count + " " + part.Path + ": " + Limit(segment.Answer.FinalText, 1500));
                    if (!segmentPass) { pass = false; break; }
                }
                if (pass && covered == parts.Count && parts.Count > 1)
                {
                    // Explicit cross-segment review, not a conclusion extrapolated from independent local approvals.
                    var allFindings = string.Join("\n", findings);
                    if (allFindings.Length > tuning.ContextWindow.Value * 2)
                        throw new InvalidOperationException("Cross-segment review findings exceed safe context; split task.");
                    var integration = await AgentRunner.RunAsync(profile, job.Stage, secret, root, request.RunDirectory,
                        prompt + "\nCross-segment review: assess interactions, missing requirements and changes together.\n" + allFindings,
                        false, path => EditablePath(root, path), ct, inventory, budget);
                    if (!await Clean(root) || await Revision(root) != sha) throw new InvalidOperationException("Cross-segment review mutated source.");
                    steps += integration.Answer.Steps; inputs += integration.PromptTokens; outputs += integration.CompletionTokens;
                    pass = integration.Answer.Reason == AgentStopReason.Completed && !integration.Answer.Refused &&
                        !integration.Answer.ServerFailed && !string.IsNullOrWhiteSpace(integration.Answer.FinalText) &&
                        integration.Answer.FinalText.TrimEnd().Split('\n').Last().Trim() == "REVIEW_PASS";
                    findings.Insert(0, "Cross-segment decision: " + Limit(integration.Answer.FinalText, 2000));
                }
                return new StageResult { Success = pass && covered == parts.Count, CandidateSha = sha,
                    Detail = "Reviewed " + covered + "/" + parts.Count + " segments.\n" + Limit(string.Join("\n", findings), 11000),
                    RoleModel = profile.ModelFor(job.Stage).Model, Steps = steps, PromptTokens = inputs, CompletionTokens = outputs };
            }
            var run = await AgentRunner.RunAsync(profile, job.Stage, secret, root, request.RunDirectory, prompt, job.Stage == Stage.Develop, path => EditablePath(root, path), ct, inventory, budget);
            var answer = run.Answer;
            bool ok = answer.Reason == AgentStopReason.Completed && !answer.Refused && !answer.ServerFailed && !string.IsNullOrWhiteSpace(answer.FinalText);
            if (job.Stage == Stage.Develop && ok) { sha = await Commit(root, sha); await CheckProtectedDiff(root, owned.BaseCommit, sha); }
            else if (!await Clean(root) || await Revision(root) != sha) throw new InvalidOperationException("Read-only stage mutated source.");
            return new StageResult { Success = ok, CandidateSha = sha, Detail = Limit(answer.FinalText, 12000), RoleModel = profile.ModelFor(job.Stage).Model, Steps = answer.Steps, PromptTokens = run.PromptTokens, CompletionTokens = run.CompletionTokens };
        }

        async Task CheckProtectedDiff(string root, string baseline, string candidate)
        {
            var paths = (await Git(root, "diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", baseline, candidate, "--"))
                .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            profile.RequireUnchangedTestScope(paths);
        }
        async Task<bool> EditablePath(string root, string path)
        {
            if (profile.IsProtectedTestPath(path)) return false;
            var argv = new[] { "-c", "core.hooksPath=" + hooks, "check-ignore", "--no-index", "--", path };
            await CheckCommandPolicy(root, "command", profile.GitExecutable, argv);
            var result = await ProcessRunner.RunAsync(profile.GitExecutable, root, argv, 15, ct, profile.ApiKeyEnvironment);
            return result.ExitCode == 1 && result.Output.Length == 0;
        }

        static string Limit(string? s, int n) => string.IsNullOrEmpty(s) ? "" : s!.Length <= n ? s : s.Substring(0, n) + "\n[Additional context omitted; inspect recorded history.]";
    }
}

