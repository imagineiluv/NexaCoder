using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <param name="Run">The subagent that did it; null: it was done in the conversation.</param>
    public sealed record DelegatedResult(AgentRunResult Result, SubagentRun? Run);

    /// <summary>
    /// Subagents for the user: starts one, asks it more, and offers one for a request that would fill the conversation. They work
    /// also when the model has no subagent tool (agent.subagent.enabled). The report goes into the conversation as its answer.
    /// </summary>
    public sealed class SubagentHost
    {
        /// <summary>"/agent review" without anything to look at in particular.</summary>
        const string ReviewTask = "Check the changes above against what the user asked for.";

        readonly CodingAgent _agent;
        readonly SubagentRunner _runner;

        public SubagentHost(CodingAgent agent, SubagentRunner runner, WorkPlaces places)
        {
            _agent = agent;
            _runner = runner;
            Places = places;
        }

        public SubagentRuns Runs => _runner.Runs;

        public WorkPlaces Places { get; }

        /// <summary>The agents that files describe.</summary>
        public OwnAgents Own { get; set; } = new("");

        /// <summary>Runs a request where the user wants it: asks for one that a subagent can do as well, without filling the conversation.</summary>
        public async Task<DelegatedResult> RunAsync(string input, IAgentObserver observer, CancellationToken cancellationToken)
        {
            if (Offer(input) is { } offer && await Places.InSubagentAsync(offer, cancellationToken) && _agent.Session.RecoveryPendingCount == 0)
                return await StartAsync(offer.Kind, input, observer, cancellationToken);
            return new DelegatedResult(await _agent.RunAsync(input, observer, cancellationToken), null);
        }

        /// <summary>
        /// The offer for a request, or null when a subagent has no advantage: it must be a question about code that takes many files,
        /// say all it means by itself, and come when the conversation is a quarter full.
        /// </summary>
        public SubagentOffer? Offer(string input)
        {
            if (_agent.Session.RecoveryPendingCount > 0 || Places.Settled == false || !RuleClassifier.TakesManyFiles(input) || Mentions.Find(input).Count > 0) return null;
            int percent = UsedPercent();
            if (percent < 25) return null;
            return new SubagentOffer(SubagentKind.Explore, input,
                $"This conversation already fills {percent}% of the context, and this question takes many files. A subagent starts with an empty context and brings back a report; what it reads stays out of here.",
                byModel: false);
        }

        int UsedPercent()
        {
            var session = _agent.Session;
            int used = Math.Max(session.LastUsage?.PromptTokens ?? 0, TokenEstimator.Estimate(session.History));
            int window = Math.Max(1, _agent.Context.Config.Llm.ContextWindow);
            return (int)Math.Min(100, used * 100L / window);
        }

        /// <summary>Has a subagent do <paramref name="task"/>, whatever agent.subagent.kinds says: the user asked for it.</summary>
        public Task<DelegatedResult> StartAsync(SubagentKind kind, string task, IAgentObserver observer, CancellationToken cancellationToken)
        {
            CheckDelegation(kind);
            if (task.Trim().Length == 0)
            {
                if (kind.Base != SubagentKind.Review) throw new ArgumentException("A subagent needs a task.");
                if (_agent.Undo.ChangedFiles().Count == 0) throw new InvalidOperationException($"NexaCoder changed no files in this session. Say what to check: /agent {kind.Name} <what>");
                task = ReviewTask;
            }

            _runner.Check(kind);
            var before = Before();
            var run = new SubagentRun(kind, task, byUser: true);
            return DoAsync(run, task, observer, async (watched, ct) =>
            {
                var changes = kind.Base == SubagentKind.Review ? await ReviewedChanges.OfSessionAsync(_agent.Context, _agent.Undo.RequestOf, ct) : null;
                return await _runner.RunForUserAsync(run, changes ?? before, _agent.Context, watched, ct);
            }, cancellationToken);
        }

        /// <summary>Asks a subagent that is done something more.</summary>
        public Task<DelegatedResult> AskAsync(SubagentRun run, string question, IAgentObserver observer, CancellationToken cancellationToken)
        {
            CheckDelegation(run.Kind);
            return DoAsync(run, question, observer, (watched, ct) => _runner.AskMoreAsync(run, question, _agent.Context, watched, ct), cancellationToken);
        }

        // Host entry points do not go through the parent's tool-call guard, and an older child may still be in Build mode.
        void CheckDelegation(SubagentKind kind)
        {
            if (_agent.Session.RecoveryPendingCount > 0)
                throw new InvalidOperationException("Recovery review is pending. Inspect current files in this conversation; switch to Build explicitly after review before delegating work.");
            if (kind.ChangesFiles && _agent.Session.Mode == AgentMode.Plan) throw new InvalidOperationException("Plan mode changes no files: /build first.");
        }

        /// <summary>Shows the subagent as a tool call of this conversation, and its report as the answer.</summary>
        async Task<DelegatedResult> DoAsync(SubagentRun run, string input, IAgentObserver observer, Func<IAgentObserver, CancellationToken, Task<(ToolResult Result, bool Finished)>> work, CancellationToken cancellationToken)
        {
            var arguments = JsonSerializer.Serialize(new Dictionary<string, string> { ["task"] = input, ["kind"] = run.Kind.Name });
            var call = new ToolCall("agent-" + Guid.NewGuid().ToString("N").Substring(0, 8), SubagentTool.ToolName, arguments);
            int steps = run.Steps;
            string From(string report) => $"[from subagent {run.Number}, {run.Kind.Name}]\n{report}";
            var answer = "";
            var reason = AgentStopReason.Cancelled;
            await _agent.AddTurnAsync(input, async () =>
            {
                observer.OnToolCall(call, SubagentTool.Summary(run.Kind, input));
                var (result, finished) = await work(CodingAgent.ProgressOfCall(call, observer), cancellationToken);
                var lines = result.Output.Split(new[] { '\n' }, 2);
                observer.OnToolResult(call, result.IsError ? result : ToolResult.Ok(lines[0]));
                reason = finished ? AgentStopReason.Completed : result.IsError && run.State != SubagentState.Stopped ? AgentStopReason.Error : AgentStopReason.MaxSteps;
                if (run.State == SubagentState.Stopped) reason = AgentStopReason.Cancelled;

                // What stands around the report is for the model; the user sees the call above it and how it ended.
                answer = result.IsError ? result.Output : run.Report;
                if (!result.IsError) observer.OnTextDelta(answer);
                return From(result.IsError || lines.Length < 2 ? result.Output : lines[1]);
            }, () => From("(It was stopped or failed before it had a report.)"), observer);
            return new DelegatedResult(new AgentRunResult(answer, run.Steps - steps, reason), run);
        }

        /// <summary>The last request and its answer, shortened: a task often goes on from them.</summary>
        string? Before()
        {
            var history = _agent.Session.History;
            var request = history.LastOrDefault(m => m.Role == Roles.User && m.Kind == MessageKind.Normal)?.Content;
            var answer = history.LastOrDefault(m => m.Role == Roles.Assistant && !string.IsNullOrWhiteSpace(m.Content))?.Content;
            if (string.IsNullOrWhiteSpace(request)) return null;
            return "[For context only, the conversation before your task]\nThe user asked: " + Short(request!, 300) + (string.IsNullOrWhiteSpace(answer) ? "" : "\nThe answer was: " + Short(answer!, 900));
        }

        static string Short(string text, int max)
        {
            text = text.Trim();
            return text.Length <= max ? text : text.Substring(0, max) + "...";
        }
    }
}
