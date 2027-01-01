using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Goals
{
    /// <summary>
    /// Works toward one goal several times (agent.goal.attempts), each time in a copy of the repository and with a little more
    /// randomness, and takes over the smallest change that passes every check. A small model that is right one time in three is
    /// right far more often in three tries, as long as something other than the model says which try was right.
    /// </summary>
    public sealed class GoalAttempts
    {
        /// <summary>Creates the agent for a copy of the repository. Disposing <c>Owner</c> ends it.</summary>
        /// <param name="sessionId">A saved session in the copy to go on with, or null.</param>
        public delegate (CodingAgent Agent, IDisposable? Owner) AgentFactory(string root, NexaConfig config, IApprovalPrompt prompt, string? sessionId);

        /// <summary>More only cost tokens.</summary>
        public const int Max = 8;

        const long MaxCopyBytes = 2L * 1024 * 1024 * 1024;

        readonly CodingAgent _agent;
        readonly AgentFactory _create;

        public GoalAttempts(CodingAgent agent, AgentFactory create)
        {
            _agent = agent;
            _create = create;
        }

        /// <summary>One try and what came of it.</summary>
        internal sealed class Attempt : IDisposable
        {
            public Attempt(int number, RepositoryCopy copy)
            {
                Number = number;
                Copy = copy;
            }

            public int Number { get; }
            public RepositoryCopy Copy { get; }
            public GoalState? State { get; set; }
            public AgentRunResult? LastRun { get; set; }
            public long Tokens { get; set; }
            public string? Error { get; set; }
            public bool OutOfTime { get; set; }
            public CopyChanges Changes { get; set; } = new(Array.Empty<CopyChange>(), Array.Empty<string>(), Array.Empty<string>());

            public bool Passed => Error is null && State?.Status == GoalStatus.Done;

            public int Steps => State?.Rounds.Sum(r => r.Steps) ?? 0;

            /// <summary>What it came to, on one line.</summary>
            public string Result => $"attempt {Number}: " +
                (Error ?? (OutOfTime ? "stopped, as another one had passed" : Passed ? $"passed (+{Changes.Files.Sum(f => f.LinesAdded)} -{Changes.Files.Sum(f => f.LinesRemoved)})"
                    : State!.Detail.Length > 0 ? State.Detail : State.LastResult));

            /// <summary>
            /// Which of the passed ones to prefer. A change that takes something out of the tests may have made them pass that way,
            /// and none at all says more about the checks than about the goal.
            /// </summary>
            public int Rank => Changes.Files.Count == 0 ? 2 : Changes.Files.Any(f => f.LinesRemoved > 0 && BugReproduction.IsTestFile(f.Path)) ? 1 : 0;

            public void Dispose() => Copy.Dispose();
        }

        /// <summary>All tries, and the one to take over (null: none passed). Disposing deletes the copies.</summary>
        internal sealed class Outcome : IDisposable
        {
            /// <summary>Why nothing was tried: the goal is worked on in the repository itself then.</summary>
            public string? NotStarted { get; set; }

            public List<Attempt> Attempts { get; } = new();

            public Attempt? Best { get; set; }

            /// <summary>Holds the copies, one folder for each.</summary>
            public string? Folder { get; set; }

            public void Dispose()
            {
                foreach (var attempt in Attempts) attempt.Dispose();
                try
                {
                    if (Folder is not null && Directory.Exists(Folder)) Directory.Delete(Folder); // unless a copy could not be deleted
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        internal async Task<Outcome> RunAsync(GoalSpec spec, GoalOptions options, IAgentObserver observer, CancellationToken cancellationToken)
        {
            int count = Math.Min(options.Attempts, Max);
            var outcome = new Outcome();
            try
            {
                outcome.NotStarted = await Task.Run(() => MakeCopies(outcome, count, observer, cancellationToken), cancellationToken);
                if (outcome.NotStarted is not null) return outcome;

                int atOnce = options.AttemptsAtOnce > 0 ? Math.Min(options.AttemptsAtOnce, count) : count;
                observer.OnNotice($"[goal] {count} attempts, each in a copy of the repository{(atOnce < count ? $", {atOnce} at a time" : "")}; the smallest change that passes is taken over (agent.goal.attempts).");
                var gate = new object();
                var clock = Stopwatch.StartNew();
                using var rest = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var slots = new SemaphoreSlim(atOnce);
                bool passed = false;
                await Task.WhenAll(outcome.Attempts.Select(attempt => Task.Run(async () =>
                {
                    try
                    {
                        await slots.WaitAsync(rest.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        attempt.OutOfTime = true;
                        return;
                    }

                    try
                    {
                        await RunOneAsync(attempt, spec, new Progress($"[attempt {attempt.Number}] ", observer, gate), rest.Token);
                        attempt.OutOfTime = !attempt.Passed && rest.IsCancellationRequested;
                        lock (gate)
                        {
                            observer.OnNotice("[goal] " + attempt.Result);

                            // The others may still find a smaller change, but not take forever over it.
                            if (attempt.Passed && !passed) rest.CancelAfter(clock.Elapsed + TimeSpan.FromSeconds(30));
                            passed |= attempt.Passed;
                        }
                    }
                    finally
                    {
                        slots.Release();
                    }
                })));
                cancellationToken.ThrowIfCancellationRequested();
                _agent.Context.Stats.Count(AgentStats.GoalAttempts, count);
                _agent.Context.Stats.Count(AgentStats.GoalAttemptsPassed, outcome.Attempts.Count(a => a.Passed));
                outcome.Best = outcome.Attempts.Where(a => a.Passed).OrderBy(a => a.Changes.Conflicts.Count).ThenBy(a => a.Rank).ThenBy(a => a.Changes.Lines).ThenBy(a => a.Changes.Files.Count).ThenBy(a => a.Number).FirstOrDefault();
                return outcome;
            }
            catch
            {
                outcome.Dispose();
                throw;
            }
        }

        string? MakeCopies(Outcome outcome, int count, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var root = _agent.Context.Root;
            if (PathUtil.Comparer.Equals(Path.GetPathRoot(root), root)) return "the repository is a whole drive";
            try
            {
                var size = RepositoryCopy.Measure(root, MaxCopyBytes, cancellationToken);
                if (size > MaxCopyBytes) return $"the repository is larger than {MaxCopyBytes / 1024 / 1024 / 1024} GB";
                var folder = Path.Combine(Path.GetTempPath(), "nexacoder-attempts", ToolCallIds.New().Substring(0, 6));
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
                if (free < size * (count + 1)) return $"{count} copies of {size / 1024 / 1024} MB need more room than the drive of the temp folder has";
                outcome.Folder = folder;
                observer.OnNotice($"[goal] Copying the repository ({Math.Max(1, size / 1024 / 1024)} MB) {count} times.");
                for (int n = 1; n <= count; n++) outcome.Attempts.Add(new Attempt(n, RepositoryCopy.Create(root, Path.Combine(folder, n.ToString()), cancellationToken)));
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                outcome.Dispose();
                outcome.Attempts.Clear();
                return "the repository could not be copied: " + ex.Message;
            }
        }

        async Task RunOneAsync(Attempt attempt, GoalSpec spec, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var copy = attempt.Copy;
            try
            {
                var context = _agent.Context;
                var session = SaveConversation(copy);
                var asking = new Forward(context.Permissions, "attempt " + attempt.Number);
                var config = ConfigFor(copy, attempt.Number);
                var (agent, owner) = _create(copy.Root, config, asking, session);
                using (owner)
                {
                    foreach (var folder in _agent.Session.Folders.Added) agent.Session.Folders.Add(folder);
                    asking.Child = agent.Context.Permissions;
                    using var liveAutoApprove = agent.Context.Permissions.FollowAutoApprove(context.Permissions);
                    foreach (var file in context.HandedOver) agent.Context.HandOver(file);
                    foreach (var note in _agent.PendingNotes) agent.AddNoteForNextTurn(note);
                    long prompt = agent.Session.TotalPromptTokens, completion = agent.Session.TotalCompletionTokens;
                    var runner = new GoalRunner(agent, config.Agent.Goal);
                    try
                    {
                        attempt.State = await runner.StartAsync(new GoalSpec(copy.Rebase(spec.Goal), spec.Checks.Select(c => GoalChecks.Parse(copy.Rebase(c.Text)))), observer, cancellationToken);
                    }
                    finally
                    {
                        prompt = agent.Session.TotalPromptTokens - prompt;
                        completion = agent.Session.TotalCompletionTokens - completion;
                        attempt.Tokens = prompt + completion;
                        _agent.Session.AddSideUsage(new TokenUsage((int)Math.Min(int.MaxValue, prompt), (int)Math.Min(int.MaxValue, completion)));
                        foreach (var count in agent.Context.Stats.Snapshot()) context.Stats.Count(count.Key, count.Value);
                        _agent.KeepTranscript(agent, $"attempt-{attempt.Number}");
                    }

                    attempt.LastRun = runner.LastRun;
                    if (attempt.State.Status == GoalStatus.Done) attempt.Changes = copy.Changes(agent.Context.Backups.Changes.Select(c => c.Target).ToList());
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not started, or its result cannot be read: the others go on.
                attempt.Error = "failed: " + ex.Message;
            }
        }

        /// <summary>The conversation so far, saved in the copy for its agent to go on with: the goal may refer to it.</summary>
        string? SaveConversation(RepositoryCopy copy)
        {
            var session = _agent.Session;
            if (session.History.Count == 0) return null;
            var store = SessionStore.ForRepository(copy.Root);
            store.Save(session);
            var path = store.PathFor(session.Id);
            File.WriteAllText(path, copy.Rebase(File.ReadAllText(path)));
            return session.Id;
        }

        /// <summary>The settings, for the copy: paths into the repository point into the copy.</summary>
        internal NexaConfig ConfigFor(RepositoryCopy copy, int number)
        {
            var main = _agent.Context.Config;
            var permissions = _agent.Context.Permissions;
            var text = JsonSerializer.Serialize(main, new JsonSerializerOptions(NexaConfig.JsonOptions) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var config = JsonSerializer.Deserialize<NexaConfig>(copy.Rebase(text), NexaConfig.JsonOptions)!;
            config.PreserveOwnerConfigPathsForCopy(main, _agent.Context.Root, copy.Root);
            config.Llm = Vary(main.Llm, number);
            config.Agent.Goal.Attempts = 1;
            config.Agent.ExamplesFolder = main.Agent.ExamplesFolder ?? _agent.Store?.Folder;
            if (main.Wiki.Path is { Length: > 0 } wiki && !Path.IsPathRooted(wiki) && PathUtil.Normalize(Path.Combine(_agent.Context.Root, wiki)) is var folder && !_agent.Context.IsInsideRoot(folder))
            {
                config.Wiki.Path = folder; // next to the repository, but not next to the copy
            }

            // As they are now, not as they were in the file.
            config.AutoApprove = permissions.AutoApprove;
            config.DefaultPermissions = permissions.DefaultEffects.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            config.Permissions.Add(new PermissionRule("edit", PathUtil.ToSlash(_agent.Context.Root) + "/**", PermissionEffect.Deny));
            return config;
        }

        /// <summary>The first try as set; the others a little more random, so they do not all fail the same way.</summary>
        internal static LlmOptions Vary(LlmOptions main, int number)
        {
            var llm = main.Clone();
            if (number <= 1) return llm;
            if (llm.EffectiveSampling().Temperature is double t && t < 1) llm.Temperature = Math.Min(1, Math.Round(t + 0.15 * (number - 1), 2));
            llm.Seed += number - 1;
            if (long.TryParse(llm.ExtraBody?["seed"]?.ToJsonString(), out var value)) llm.ExtraBody["seed"] = value + number - 1;
            return llm;
        }

        /// <summary>
        /// Puts the change of an attempt into the repository, as one request of the session that /undo takes back. Returns why it
        /// could not, or null. The user is asked when edits are asked about: in the copies they were not.
        /// </summary>
        internal async Task<string?> ApplyAsync(Attempt attempt, int of, string request, string answer, CancellationToken cancellationToken)
        {
            var context = _agent.Context;
            var files = attempt.Changes.Files;
            if (FileMutationScope.From(request, context) is { } scope && files.Select(f => f.Path).FirstOrDefault(p => !scope.Allows(context.ResolvePath(p))) is { } outside)
                return $"it changes {outside}. {scope.Describe(context)}";
            if (attempt.Changes.Conflicts.Count > 0) return "these files were changed in the repository in the meantime: " + string.Join(", ", attempt.Changes.Conflicts);
            if (files.Select(f => f.Path).FirstOrDefault(p => context.Permissions.Evaluate("edit", p) == PermissionEffect.Deny) is { } denied) return $"edit of {denied} is blocked by a permission rule.";
            if (files.Any(f => !context.IsInsideRoot(context.ResolvePath(f.Path)))) return "Unsafe target path in candidate edits.";
            var ask = files.Select(f => f.Path).FirstOrDefault(p => context.Permissions.Evaluate("edit", p) == PermissionEffect.Ask);
            if (ask is not null)
            {
                var title = $"Take over attempt {attempt.Number} of {of}: {string.Join(", ", files.Select(f => f.Path))} (+{files.Sum(f => f.LinesAdded)} -{files.Sum(f => f.LinesRemoved)})";
                var answered = await context.Permissions.RequestAsync(new PermissionRequest("edit", ask, title, string.Concat(files.Select(f => f.Diff))), cancellationToken);
                if (!answered.Allowed) return answered.Reason;
            }
            // A collective approval for an ordinary edit cannot cover a secret or a repository-specific Ask.
            foreach (var file in files.Where(f => f.Path != ask && context.Permissions.RequiresExplicitApproval("edit", f.Path)))
            {
                var permission = await context.Permissions.RequestAsync(new PermissionRequest("edit", file.Path, $"Take over {file.Path}", file.Diff), cancellationToken);
                if (!permission.Allowed) return permission.Reason;
            }

            string? problem = null;
            _agent.AddTurn(request, () =>
            {
                problem = Write(attempt);
                return problem is null ? answer : "The change could not be taken over: " + problem;
            });
            return problem;
        }

        string? Write(Attempt attempt)
        {
            var backups = _agent.Context.Backups;
            int before = backups.Changes.Count;
            try
            {
                foreach (var file in attempt.Changes.Files)
                {
                    var target = _agent.Context.ResolvePath(file.Path);
                    if (!_agent.Context.IsInsideRoot(target)) throw new IOException("Unsafe target path in candidate edits.");
                    backups.Save(target);
                    if (file.Deleted)
                    {
                        File.Delete(target);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(Path.Combine(attempt.Copy.Root, file.Path), target, overwrite: true);
                        File.SetLastWriteTimeUtc(target, DateTime.UtcNow); // newer than what was built here before
                        backups.Written(target);
                    }

                    _agent.Context.Tracker.Forget(target);
                }

                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var change in backups.Changes.Skip(before).Reverse().ToList())
                {
                    try
                    {
                        BackupStore.PutBack(change.Target, change.Backup);
                    }
                    catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                    {
                        return ex.Message + " Some files are changed: /undo puts them back.";
                    }
                }

                backups.RemoveAfter(before);
                return ex.Message;
            }
        }

        /// <summary>
        /// Questions of an attempt go to the user through the session's own permissions, one at a time, and "always" holds for all.
        /// Changing the copy needs no question: the result is asked about before it is taken over.
        /// </summary>
        sealed class Forward : IForwardedApprovalPrompt
        {
            readonly PermissionEngine _main;

            readonly string _name;

            public Forward(PermissionEngine main, string name)
            {
                _main = main;
                _name = name;
            }

            public PermissionEngine? Child { get; set; }

            public async Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
            {
                if (request.Action.Equals("edit", StringComparison.OrdinalIgnoreCase) && !Path.IsPathRooted(request.Resource)
                    && Child?.RequiresExplicitApproval(request.Action, request.Resource) != true
                    && !_main.RequiresExplicitApproval(request.Action, request.Resource)) return new ApprovalDecision(ApprovalAnswer.Yes);
                if (Child is { UntrustedInput: true }) _main.UntrustedInput = true;
                _main.Asker = _name;
                var answer = await _main.RequestAsync(request with { Passing = true }, cancellationToken);
                return new ApprovalDecision(answer.Allowed ? ApprovalAnswer.Yes : ApprovalAnswer.No, answer.Reason);
            }
        }

        /// <summary>Shows what an attempt does as notices; its text and its tokens are its own.</summary>
        sealed class Progress : NullAgentObserver
        {
            readonly string _prefix;
            readonly IAgentObserver _observer;
            readonly object _gate;

            public Progress(string prefix, IAgentObserver observer, object gate)
            {
                _prefix = prefix;
                _observer = observer;
                _gate = gate;
            }

            public override void OnToolCall(ToolCall call, string summary) => OnNotice(summary);

            public override void OnNotice(string message)
            {
                lock (_gate) _observer.OnNotice(_prefix + message);
            }
        }
    }
}
