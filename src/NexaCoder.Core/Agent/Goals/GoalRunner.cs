using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Goals
{
    /// <summary>
    /// Works toward a goal over several requests: after each one NexaCoder runs the goal's checks itself, and sends what failed as
    /// the next request, until every check passes, a limit is reached, or going on makes no sense. The model never decides that
    /// the goal is reached.
    /// </summary>
    public sealed class GoalRunner
    {
        const int MaxFailureChars = 1500;

        static readonly Regex BlockedAnswer = new(@"^[\s*_#>`]*BLOCKED[\s*_]*[:：][\s*_]*", RegexOptions.CultureInvariant);

        // "@file" attaches the file; once, with the first request, is enough.
        static readonly Regex Mention = new(@"(?<!\S)@(?=\S)", RegexOptions.CultureInvariant);
        static readonly Regex Digits = new(@"\d+", RegexOptions.CultureInvariant);

        readonly CodingAgent _agent;
        readonly GoalOptions _options;
        readonly GoalJudge _judge;

        /// <summary>A goal that only the model can judge gets no more rounds than this.</summary>
        const int MaxJudgedRounds = 2;

        public GoalRunner(CodingAgent agent, GoalOptions options)
        {
            _agent = agent;
            _options = options;
            _judge = new GoalJudge(agent, options);
        }

        /// <summary>Checks for a goal without any, to be confirmed by the user: the build, and the tests when the model says they matter.</summary>
        public Task<IReadOnlyList<IGoalCheck>> ProposeChecksAsync(string goal, CancellationToken cancellationToken) => _judge.ProposeAsync(goal, cancellationToken);

        /// <summary>How the last round's request ended.</summary>
        public AgentRunResult? LastRun { get; private set; }

        /// <summary>Raised when a round starts and when the goal ends.</summary>
        public event Action<GoalState>? Changed;

        /// <summary>Starts a goal. Throws <see cref="InvalidOperationException"/>, with a text for the user, in plan mode.</summary>
        public Task<GoalState> StartAsync(GoalSpec spec, IAgentObserver observer, CancellationToken cancellationToken)
        {
            CheckMode();
            var state = new GoalState(spec, _agent.Session.Turns + 1);
            if (_options.CumulativeLimits || spec.Persistent)
            {
                state.PersistentBudget = new PersistentGoalBudget(_options.MaxRounds, _options.MaxTotalSteps, _options.MaxMinutes, Math.Max(1, _options.NoProgressRounds));
                if (_options.Attempts > 1)
                    return Task.FromResult(RejectPersistent(state, "Persistent goals require a single attempt (agent.goal.attempts=1).", observer));
                return RunPersistentAsync(state, ct => RunAsync(state, FirstRequest(spec, IsBug(spec)), observer, ct), observer, cancellationToken, resume: false);
            }
            _agent.Session.Goal = state;
            // What only the model judges cannot tell a good attempt from a bad one.
            return _options.Attempts > 1 && _agent.GoalAttempts is { } attempts && spec.Checks.Any(c => c is not JudgeCheck)
                ? RunAttemptsAsync(attempts, state, observer, cancellationToken)
                : RunAsync(state, FirstRequest(spec, IsBug(spec)), observer, cancellationToken);
        }

        /// <summary>Works in copies of the repository first (agent.goal.attempts), and takes over the best result.</summary>
        async Task<GoalState> RunAttemptsAsync(GoalAttempts attempts, GoalState state, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var spec = state.Spec;
            state.Round = state.LastRound = 1;
            Changed?.Invoke(state);
            try
            {
                using var outcome = await attempts.RunAsync(spec, _options, observer, cancellationToken);
                if (outcome.NotStarted is { } reason)
                {
                    observer.OnNotice($"[goal] Not tried in copies: {reason}. Working in the repository itself.");
                    return await RunAsync(state, FirstRequest(spec, IsBug(spec)), observer, cancellationToken);
                }

                // The one taken over comes last: it is where the goal stands.
                int count = outcome.Attempts.Count;
                var best = outcome.Best;
                foreach (var a in outcome.Attempts.OrderBy(a => a == best ? 1 : 0))
                {
                    state.Rounds.Add(new GoalRound(state.StartTurn, a.Steps, a.Tokens, a.Changes.Files.Count, a.Result));
                }

                state.Round = state.LastRound = state.Rounds.Count;
                var request = spec.Goal + "\n\n[goal] This is done when every check passes:\n" + spec.ListChecks();
                if (best is null)
                {
                    LastRun = outcome.Attempts.Select(a => a.LastRun).FirstOrDefault(r => r is not null);
                    _agent.AddTurn(request, () => $"None of {count} attempts, each in a copy of the repository, reached the goal. The repository was not changed.\n" +
                                                  string.Join("\n", outcome.Attempts.Select(a => "- " + a.Result)));
                    return End(state, GoalStatus.LimitReached, $"none of {count} attempts passed, and the repository was not changed. /goal resume works in the repository itself.", observer);
                }

                LastRun = best.LastRun;
                var answer = best.Copy.RebaseBack(best.LastRun?.FinalText ?? "");
                if (await attempts.ApplyAsync(best, count, request, answer, cancellationToken) is { } problem)
                {
                    return End(state, GoalStatus.Stopped, $"attempt {best.Number} passed, but was not taken over: {problem}", observer);
                }

                observer.OnTextDelta(answer);
                foreach (var check in best.State!.Spec.Checks.Skip(spec.Checks.Count)) state.Spec = state.Spec.With(check); // the test that showed the bug
                var files = best.Changes.Files;
                observer.OnNotice(files.Count == 0
                    ? "[goal] The attempts pass without a change to the repository. Do the checks say enough?"
                    : $"[goal] Took over attempt {best.Number} of {count}: {string.Join(", ", files.Select(f => f.Path))} (+{files.Sum(f => f.LinesAdded)} -{files.Sum(f => f.LinesRemoved)}).");
                if (best.Changes.LeftOut.Count > 0)
                {
                    observer.OnNotice("[goal] Also changed in the copy, by a command or a build, and not taken over: " + string.Join(", ", best.Changes.LeftOut.Take(5)) + (best.Changes.LeftOut.Count > 5 ? ", ..." : ""));
                }

                var result = await CheckAsync(state.Spec, observer, cancellationToken);
                if (result.Passed) return End(state, GoalStatus.Done, "", observer);
                if (result.CannotRun) return End(state, GoalStatus.Stopped, "a check cannot run: " + result.Summary, observer);
                observer.OnNotice("[goal] What passed in the copy does not pass in the repository; going on here.");
                return await RunAsync(state, NextRequest(state.Spec, result.Report), observer, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return End(state, GoalStatus.Stopped, "stopped by the user.", observer);
            }
        }

        /// <summary>Goes on with the session's goal, with new limits. The checks run first: the user may have fixed it by hand.</summary>
        public Task<GoalState> ResumeAsync(IAgentObserver observer, CancellationToken cancellationToken)
        {
            CheckMode();
            var state = _agent.Session.Goal ?? throw new InvalidOperationException("This session has no goal. Start one with /goal <what> --check <check>.");
            if (state.PersistentBudget is not null)
                return RunPersistentAsync(state, ct => ResumeCoreAsync(state, observer, ct), observer, cancellationToken, resume: true);
            if (_options.CumulativeLimits)
                return Task.FromResult(End(state, GoalStatus.Stopped, "This is a legacy goal without a persistent budget; start a new persistent goal explicitly.", observer));
            return ResumeCoreAsync(state, observer, cancellationToken);
        }

        async Task<GoalState> ResumeCoreAsync(GoalState state, IAgentObserver observer, CancellationToken cancellationToken)
        {
            state.Status = GoalStatus.Running;
            state.Detail = "";
            (bool Passed, bool CannotRun, string Summary, string Report) check;
            try
            {
                check = await CheckAsync(state.Spec, observer, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return End(state, GoalStatus.Stopped, "stopped by the user.", observer);
            }

            if (check.Passed && !state.Spec.Checks.Any(c => c is JudgeCheck)) return End(state, GoalStatus.Done, "", observer);
            if (check.CannotRun) return End(state, GoalStatus.Stopped, "a check cannot run: " + check.Summary, observer);
            if (state.PersistentBudget is { } budget && !check.Passed)
            {
                var signature = FailureSignature(check.Report);
                if (signature == budget.LastFailureSignature && budget.StalledRounds >= budget.MaxNoProgressRounds)
                    return End(state, GoalStatus.Blocked, "The persistent goal still has the same failed checks; change the evidence or start a new goal explicitly.", observer);
                if (signature != budget.LastFailureSignature) { budget.StalledRounds = 0; budget.LastFailureSignature = null; }
            }
            if (check.Passed) check.Report = "- " + state.LastResult;
            return await RunAsync(state, NextRequest(state.Spec, check.Report), observer, cancellationToken);
        }

        async Task<GoalState> RunPersistentAsync(GoalState state, Func<CancellationToken, Task<GoalState>> action,
            IAgentObserver observer, CancellationToken cancellationToken, bool resume)
        {
            using var lease = _agent.AcquirePersistentGoalLease(observer);
            if (lease is null) return RejectPersistent(state, "Persistent goal checkpoint is busy or unavailable; no work was started.", observer);
            var budget = state.PersistentBudget!;
            if (!budget.ValidFor(state.Rounds) || budget.InFlight)
                return RejectPersistent(state, "Persistent goal checkpoint is interrupted or invalid; review the workspace before starting a new goal.", observer);
            if (resume && !_agent.PersistentGoalCheckpointMatches(state))
                return RejectPersistent(state, "Persistent goal checkpoint is missing or has changed; reload and review before continuing.", observer);
            if (!resume) _agent.Session.Goal = state;
            if (state.Status == GoalStatus.Done) return state;
            if (state.Rounds.Count >= budget.MaxRounds || budget.RemainingSteps(state.Rounds) == 0 || budget.RemainingMilliseconds <= 0 ||
                (state.Spec.Checks.All(c => c is JudgeCheck) && state.Rounds.Count >= MaxJudgedRounds))
                return End(state, GoalStatus.LimitReached, "The original persistent goal budget is exhausted; start a new goal to authorize new limits.", observer);
            if (cancellationToken.IsCancellationRequested)
                return End(state, GoalStatus.Stopped, "stopped by the user.", observer);

            state.Status = GoalStatus.Running;
            budget.InFlight = true;
            if (!_agent.TryCheckpointPersistentGoal(observer))
                return End(state, GoalStatus.Stopped, "Persistent goal checkpoint could not be written; no work was started.", observer);

            var clock = Stopwatch.StartNew();
            using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            time.CancelAfter((int)budget.RemainingMilliseconds);
            bool finished = false;
            try
            {
                await action(time.Token);
                finished = true;
                if (time.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    state.Status = GoalStatus.LimitReached;
                    state.Detail = "The original persistent goal time budget is exhausted.";
                }
                return state;
            }
            finally
            {
                // On exceptions or process interruption the reservation is deliberately left in flight.
                if (finished)
                {
                    budget.UsedMilliseconds = Math.Min((long)budget.MaxMinutes * 60000L, budget.UsedMilliseconds + clock.ElapsedMilliseconds);
                    budget.InFlight = false;
                    if (!_agent.TryCheckpointPersistentGoal(observer))
                    {
                        budget.InFlight = true;
                        state.Status = GoalStatus.Stopped;
                        state.Detail = "Persistent goal completion checkpoint failed; review the workspace before starting a new goal.";
                    }
                    Changed?.Invoke(state);
                }
            }
        }
        GoalState RejectPersistent(GoalState current, string detail, IAgentObserver observer)
        {
            // Do not mutate a live owner's state or overwrite a stale/missing checkpoint on refusal.
            var refused = new GoalState(current.Spec, current.StartTurn) { Status = GoalStatus.Stopped, Detail = detail };
            refused.Rounds.AddRange(current.Rounds);
            observer.OnNotice("[goal] " + detail);
            Changed?.Invoke(refused);
            return refused;
        }

        /// <summary>
        /// Whether the bug is to be shown by a test first. The fixed steps of agent.pipeline change the code first; a goal that
        /// names the only files to change leaves no room for a new test.
        /// </summary>
        bool IsBug(GoalSpec spec) => _options.ReproduceFirst && _agent.Pipeline is null && Recipes.KindOf(spec.Goal) == Recipes.Bug &&
            FileMutationScope.From(spec.Goal, _agent.Context) is null;

        void CheckMode()
        {
            if (_agent.Session.Mode == AgentMode.Plan) throw new InvalidOperationException("Plan mode cannot change files: switch to build mode first.");
        }

        async Task<GoalState> RunAsync(GoalState state, string request, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var session = _agent.Session;
            var backups = _agent.Context.Backups;
            int stepsLeft = state.PersistentBudget?.RemainingSteps(state.Rounds) ?? Math.Max(1, _options.MaxTotalSteps);
            int unchanged = state.PersistentBudget?.StalledRounds ?? 0;
            string? lastFailure = state.PersistentBudget?.LastFailureSignature;
            int maxNoProgress = state.PersistentBudget?.MaxNoProgressRounds ?? Math.Max(1, _options.NoProgressRounds);
            int maxRounds = state.PersistentBudget is { } budget ? budget.MaxRounds - state.Rounds.Count : Math.Max(1, _options.MaxRounds);
            if (state.Spec.Checks.All(c => c is JudgeCheck)) maxRounds = Math.Min(maxRounds, state.PersistentBudget is null ? MaxJudgedRounds : MaxJudgedRounds - state.Rounds.Count);
            state.LastRound = state.Rounds.Count + maxRounds;
            bool judged = false;
            using var bug = IsBug(state.Spec) && state.Rounds.Count == 0 ? new BugReproduction(_agent.Context, state.StartTurn) : null;
            bool reproduced = false;
            var clock = Stopwatch.StartNew();
            using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (state.PersistentBudget is null && _options.MaxMinutes > 0) time.CancelAfter(TimeSpan.FromMinutes(_options.MaxMinutes));

            try
            {
                for (bool first = true; ; first = false)
                {
                    state.Round = state.Rounds.Count + 1;
                    Changed?.Invoke(state);
                    observer.OnNotice($"[goal] Round {state.Round}/{state.LastRound}" + (state.LastResult.Length > 0 ? $" (last check: {state.LastResult})" : ""));
                    int version = backups.Version;
                    long tokens = session.TotalPromptTokens + session.TotalCompletionTokens;

                    // The kind of work stays the same: keep the tools the round before ended with.
                    if (!first) _agent.KeepTools();
                    _agent.StepLimit = stepsLeft;
                    _agent.TestsFollow = true;
                    AgentRunResult run;
                    try
                    {
                        run = await _agent.RunAsync(request, observer, time.Token);
                    }
                    finally
                    {
                        _agent.TestsFollow = false;
                    }

                    LastRun = run;
                    stepsLeft -= run.Steps;

                    int files = backups.ChangedSince(version).Count();
                    void Record(string result) => state.Rounds.Add(new GoalRound(session.Turns, run.Steps, session.TotalPromptTokens + session.TotalCompletionTokens - tokens, files, result));

                    if (run.Reason == AgentStopReason.Cancelled)
                    {
                        Record("stopped");
                        return Stopped();
                    }

                    if (run.Reason == AgentStopReason.Error)
                    {
                        Record("error");
                        return End(state, GoalStatus.Stopped, OneLine(run.FinalText), observer);
                    }

                    if (BlockedAnswer.Match(run.FinalText) is { Success: true } blocked)
                    {
                        Record("the model needs the user");
                        return End(state, GoalStatus.Blocked, OneLine(run.FinalText.Substring(blocked.Length)), observer);
                    }

                    if (bug?.Check is { } test && !reproduced)
                    {
                        reproduced = true;
                        _agent.Context.Stats.Count(AgentStats.GoalReproduced);
                        if (state.Spec.Checks.All(c => c.Text != test)) state.Spec = state.Spec.With(GoalChecks.Parse(test));
                        observer.OnNotice("[goal] A new test showed the bug; it is a check of the goal now: " + test);
                    }

                    (bool Passed, bool CannotRun, string Summary, string Report) check;
                    try
                    {
                        check = await CheckAsync(state.Spec, observer, time.Token);
                        bool asked = state.Spec.Checks.Any(c => c is JudgeCheck);
                        var mode = (_options.Judge ?? "").Trim().ToLowerInvariant();
                        if (check.Passed && (asked || mode == "on" || (mode == "auto" && !judged)))
                        {
                            judged = true;
                            var verdict = await _judge.JudgeAsync(state, run.FinalText, time.Token);
                            if (verdict is { Passed: false }) check = (false, false, "judge: " + OneLine(verdict.Report), "- judge: " + verdict.Report);
                            else if (verdict is null && state.Spec.Checks.All(c => c is JudgeCheck)) check = (false, true, "judge: the model gave no usable verdict", "");
                        }
                    }
                    catch (OperationCanceledException) when (time.IsCancellationRequested)
                    {
                        Record("stopped");
                        return Stopped();
                    }

                    Record(check.Passed ? "all checks passed" : check.Summary);
                    if (check.Passed) _agent.MarkVerified();
                    if (check.Passed && bug is not null && !reproduced) observer.OnNotice("[goal] No new test failed before the fix, so nothing shows that this was the bug.");
                    if (check.Passed) return End(state, GoalStatus.Done, "", observer);
                    if (check.CannotRun) return End(state, GoalStatus.Stopped, "a check cannot run: " + check.Summary, observer);

                    // Persistent work measures check evidence, not how many files the model changed.
                    // Do not strip meaningful numbers (test counts, expected and actual values) from its evidence.
                    var failure = state.PersistentBudget is null ? Digits.Replace(check.Report, "#") : FailureSignature(check.Report);
                    unchanged = state.PersistentBudget is null && files > 0 ? 0 : failure == lastFailure || lastFailure is null ? unchanged + 1 : 1;
                    lastFailure = failure;
                    if (state.PersistentBudget is { } progress)
                    {
                        progress.StalledRounds = unchanged;
                        progress.LastFailureSignature = failure;
                    }
                    if (unchanged >= maxNoProgress && state.Round < state.LastRound && stepsLeft > 0 &&
                        _agent.Escalate($"{unchanged} rounds without progress", observer))
                    {
                        unchanged = 0;
                        if (state.PersistentBudget is { } progressAfterEscalation) progressAfterEscalation.StalledRounds = 0;
                    }

                    if (unchanged >= maxNoProgress)
                    {
                        return End(state, GoalStatus.Blocked, state.PersistentBudget is null
                            ? $"{unchanged} rounds changed no file and failed the same way: {check.Summary}"
                            : $"{unchanged} persistent rounds failed the same checks without improved evidence: {check.Summary}", observer);
                    }

                    if (state.Round >= state.LastRound) return End(state, GoalStatus.LimitReached, $"{maxRounds} rounds (agent.goal.maxRounds); still open: {check.Summary}", observer);
                    if (stepsLeft <= 0) return End(state, GoalStatus.LimitReached, $"{state.PersistentBudget?.MaxSteps ?? _options.MaxTotalSteps} steps (agent.goal.maxTotalSteps); still open: {check.Summary}", observer);
                    request = NextRequest(state.Spec, check.Report);
                }
            }
            finally
            {
                _agent.StepLimit = null;
            }

            GoalState Stopped() => cancellationToken.IsCancellationRequested
                ? End(state, GoalStatus.Stopped, "stopped by the user.", observer)
                : End(state, GoalStatus.LimitReached, $"{clock.Elapsed.TotalMinutes:0} minutes (agent.goal.maxMinutes).", observer);
        }

        GoalState End(GoalState state, GoalStatus status, string detail, IAgentObserver observer)
        {
            state.Status = status;
            state.Detail = detail;
            _agent.Checkpoint(observer);
            Changed?.Invoke(state);
            return state;
        }

        /// <summary>Runs the checks in order. After a failed build the tests are not worth running.</summary>
        async Task<(bool Passed, bool CannotRun, string Summary, string Report)> CheckAsync(GoalSpec spec, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var failed = new List<string>();
            var report = new StringBuilder();
            bool buildFailed = false;
            foreach (var check in spec.Checks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (buildFailed && (check.Text == "test" || check.Text.StartsWith("test ", StringComparison.Ordinal)))
                {
                    failed.Add(check.Text);
                    report.Append($"- {check.Text}: not run, the build fails\n");
                    continue;
                }

                var result = await check.RunAsync(_agent.Context, _agent.Tools, observer, cancellationToken);
                if (result.Passed) continue;
                failed.Add(check.Text);
                buildFailed |= check.Text == "build";
                if (result.CannotRun) return (false, true, check.Text + ": " + OneLine(result.Report), result.Report);

                report.Append($"- {check.Text}:\n").Append(FirstPart(result.Report)).Append('\n');
            }

            return (failed.Count == 0, false, string.Join(", ", failed) + " failed", report.ToString().TrimEnd());
        }

        static string FailureSignature(string report)
        {
            using var hash = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(report.Trim()))).Replace("-", "");
        }
        static string FirstRequest(GoalSpec spec, bool bug) =>
            spec.Goal + "\n\n[goal] This is done when every check passes. NexaCoder runs them after your answer:\n" + spec.ListChecks() + "\n" + (bug ? BugReproduction.Hint + "\n" : "") + BlockedHint;

        static string NextRequest(GoalSpec spec, string report) =>
            "[goal] The goal is not reached yet. The goal:\n" + Mention.Replace(spec.Goal, "") + "\n\nThese checks fail:\n" + report +
            "\n\nFind the cause, fix it and continue toward the goal. If an approach did not work, try another one. " + BlockedHint;

        const string BlockedHint = "If you cannot go on without the user (a decision, access, missing information), start your answer with BLOCKED: and say what you need.";

        static string FirstPart(string text)
        {
            text = text.Trim();
            if (text.Length <= MaxFailureChars) return text;
            int line = text.LastIndexOf('\n', MaxFailureChars);
            return text.Substring(0, line > 0 ? line : MaxFailureChars) + "\n... (cut)";
        }

        static string OneLine(string text)
        {
            var line = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();
            return line.Length <= 300 ? line : line.Substring(0, 297) + "...";
        }
    }
}
