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
            _agent.Session.Goal = state;
            return RunAsync(state, FirstRequest(spec, IsBug(spec)), observer, cancellationToken);
        }

        /// <summary>Goes on with the session's goal, with new limits. The checks run first: the user may have fixed it by hand.</summary>
        public async Task<GoalState> ResumeAsync(IAgentObserver observer, CancellationToken cancellationToken)
        {
            CheckMode();
            var state = _agent.Session.Goal ?? throw new InvalidOperationException("This session has no goal. Start one with /goal <what> --check <check>.");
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
            if (check.Passed) check.Report = "- " + state.LastResult;
            return await RunAsync(state, NextRequest(state.Spec, check.Report), observer, cancellationToken);
        }

        bool IsBug(GoalSpec spec) => _options.ReproduceFirst && Recipes.KindOf(spec.Goal) == Recipes.Bug;

        void CheckMode()
        {
            if (_agent.Session.Mode == AgentMode.Plan) throw new InvalidOperationException("Plan mode cannot change files: switch to build mode first.");
        }

        async Task<GoalState> RunAsync(GoalState state, string request, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var session = _agent.Session;
            var backups = _agent.Context.Backups;
            int stepsLeft = Math.Max(1, _options.MaxTotalSteps);
            int unchanged = 0;
            string? lastFailure = null;
            int maxRounds = Math.Max(1, _options.MaxRounds);
            if (state.Spec.Checks.All(c => c is JudgeCheck)) maxRounds = Math.Min(maxRounds, MaxJudgedRounds);
            state.LastRound = state.Rounds.Count + maxRounds;
            bool judged = false;
            using var bug = IsBug(state.Spec) && state.Rounds.Count == 0 ? new BugReproduction(_agent.Context, state.StartTurn) : null;
            bool reproduced = false;
            var clock = Stopwatch.StartNew();
            using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_options.MaxMinutes > 0) time.CancelAfter(TimeSpan.FromMinutes(_options.MaxMinutes));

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
                    var run = await _agent.RunAsync(request, observer, time.Token);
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

                    // Times and counts differ from run to run: they are no progress.
                    var failure = Digits.Replace(check.Report, "#");
                    unchanged = files > 0 ? 0 : failure == lastFailure || lastFailure is null ? unchanged + 1 : 1;
                    lastFailure = failure;
                    if (unchanged >= Math.Max(1, _options.NoProgressRounds) && state.Round < state.LastRound && stepsLeft > 0 &&
                        _agent.Escalate($"{unchanged} rounds without progress", observer))
                    {
                        unchanged = 0;
                    }

                    if (unchanged >= Math.Max(1, _options.NoProgressRounds))
                    {
                        return End(state, GoalStatus.Blocked, $"{unchanged} rounds changed no file and failed the same way: {check.Summary}", observer);
                    }

                    if (state.Round >= state.LastRound) return End(state, GoalStatus.LimitReached, $"{maxRounds} rounds (agent.goal.maxRounds); still open: {check.Summary}", observer);
                    if (stepsLeft <= 0) return End(state, GoalStatus.LimitReached, $"{_options.MaxTotalSteps} steps (agent.goal.maxTotalSteps); still open: {check.Summary}", observer);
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
