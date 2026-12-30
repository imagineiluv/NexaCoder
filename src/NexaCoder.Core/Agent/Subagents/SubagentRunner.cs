using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <summary>
    /// Runs one subagent and turns its last answer into a tool result. It shares the parent's permissions, backups, build
    /// state and counters; the conversation, the tools and the record of what was read are its own.
    /// </summary>
    public sealed class SubagentRunner
    {
        readonly ILlmClient _llm;
        readonly ToolRegistry _tools;
        readonly SystemPromptBuilder _prompt;
        readonly AgentSession _parent;
        readonly Func<TranscriptLog?>? _newLog;
        readonly LlmOptions? _otherModel;

        /// <param name="tools">The parent's tools, from which each kind takes its own.</param>
        /// <param name="newLog">Where the next subagent's conversation is written; it is not saved in any other way.</param>
        /// <param name="otherModel">The settings <paramref name="llm"/> was made with, when it is not the parent's.</param>
        public SubagentRunner(ILlmClient llm, ToolRegistry tools, SystemPromptBuilder prompt, AgentSession parent, Func<TranscriptLog?>? newLog = null, LlmOptions? otherModel = null)
        {
            _llm = llm;
            _tools = tools;
            _prompt = prompt;
            _parent = parent;
            _newLog = newLog;
            _otherModel = otherModel;
        }

        /// <summary>The list the runs are added to, for whoever shows them. Two runners of one session share it.</summary>
        public SubagentRuns Runs { get; set; } = new();

        /// <summary>Gives a new subagent, before it starts, what the main agent has besides its tools, such as the code its task is about.</summary>
        public Action<CodingAgent, ToolContext, SubagentRun>? Prepare { get; set; }

        /// <returns>The tool result, and whether the subagent finished its task.</returns>
        public async Task<(ToolResult Result, bool Finished)> RunAsync(SubagentKind kind, string task, string? paths, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var changes = kind.Base == SubagentKind.Review ? await ReviewedChanges.OfRequestAsync(context, _parent.CurrentRequest, cancellationToken) : null;
            return await StartAsync(new SubagentRun(kind, task, byUser: false), kind == SubagentKind.Architect ? task : Request(task, paths, changes), context, observer, cancellationToken);
        }

        /// <summary>Throws <see cref="InvalidOperationException"/> when an own agent would have no tools.</summary>
        internal void Check(SubagentKind kind) => kind.Tools(_tools);

        /// <summary>Starts a subagent for the user.</summary>
        /// <param name="before">What stands before the task: what the conversation was about until now, for a task such as "and who calls that?", or the changes to review; or null.</param>
        internal Task<(ToolResult Result, bool Finished)> RunForUserAsync(SubagentRun run, string? before, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken) =>
            StartAsync(run, before is null ? run.Task : $"{before}\n\n[Your task]\n{run.Task}", context, observer, cancellationToken);

        Task<(ToolResult Result, bool Finished)> StartAsync(SubagentRun run, string request, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var kind = run.Kind;
            var config = _otherModel is null ? context.Config : context.Config.WithLlm(_otherModel);
            if (kind == SubagentKind.Architect) config = config.ThinkingAlways();
            var childContext = new ToolContext
            {
                Root = context.Root,
                Config = config,
                Permissions = context.Permissions,
                Backups = context.Backups,
                Walker = context.Walker,
                Verification = context.Verification,
                Stats = context.Stats,
                Others = context.Others,

                // Its own: the parent has not seen what the subagent read, so it must still read a file before it edits it.
                Tracker = new FileTracker(),
            };
            var tools = kind.Tools(_tools).Hide(ModelProfile.For(config).WithoutTools);
            run.Agent = new CodingAgent(_llm, tools, childContext, _prompt.ForSubagent(kind.RulesFor(config, out var cut), config), new AgentSession { Mode = _parent.Mode }, _newLog?.Invoke(),
                childSteps: kind.MaxSteps(context.Config.Agent.Subagent));
            run.Context = childContext;
            Prepare?.Invoke(run.Agent, childContext, run);
            if (run.Agent.Follow is { } follow)
            {
                run.Agent.Follow = async (about, notice, ct) =>
                {
                    var followed = await follow(about, notice, ct);
                    if (followed is { HasCode: true }) run.HasSeenCode = true;
                    return followed;
                };
            }

            if (cut) observer.OnNotice($"Only the beginning of {kind.Path} fits this model.");
            context.Stats.Count("subagent." + kind.Base.Name);
            run.Shown = Runs.Add(run);
            return AskAsync(run, run.Task, request, context, observer, cancellationToken);
        }

        /// <summary>Asks a subagent that is done something more: it still has its conversation.</summary>
        internal Task<(ToolResult Result, bool Finished)> AskMoreAsync(SubagentRun run, string question, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken)
        {
            if (!run.CanAsk) throw new InvalidOperationException($"Subagent {run.Number} cannot be asked anything now.");
            return AskAsync(run, question, question, context, observer, cancellationToken);
        }

        async Task<(ToolResult Result, bool Finished)> AskAsync(SubagentRun run, string question, string request, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var options = context.Config.Agent.Subagent;
            var (kind, child) = (run.Kind, run.Agent!);
            var history = child.Session.History;
            bool first = history.Count == 0;
            int maxSteps = kind.MaxSteps(options);
            int before = context.Backups.Version;
            var state = SubagentState.Failed;
            string shown = "";
            string? unfinished = null;

            // Ends this subagent only: by its time limit, or by SubagentRun.Stop. The caller's token ends the whole request.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var progress = new Progress($"[subagent {kind.Name}] ", _parent, observer, run, new TimeLimit(options.TimeoutSeconds, maxSteps, limit));
            run.Begin(question, limit);
            try
            {
                // Only for this call: the value does not flow back to the caller.
                context.Permissions.Asker = "subagent " + kind.Name;
                var result = await child.RunChildAsync(request, progress, limit.Token);

                cancellationToken.ThrowIfCancellationRequested();
                context.Stats.Count(AgentStats.SubagentSteps, result.Steps);
                var changed = context.Backups.ChangedSince(before).Select(context.Display).ToList();
                var changes = changed.Count == 0 ? "" : $"\n\n[note] It changed: {string.Join(", ", changed)}. Read these files again before you edit them.";
                if (result.Reason == AgentStopReason.Error)
                {
                    shown = result.FinalText;
                    return (ToolResult.Error($"The subagent stopped after {result.Steps} step(s): {result.FinalText}{changes}"), false);
                }

                bool stopped = result.Reason == AgentStopReason.Cancelled && run.IsStopping;
                unfinished = result.Reason switch
                {
                    AgentStopReason.Completed => null,
                    AgentStopReason.Cancelled => stopped ? "the user stopped it" : $"it ran out of time ({progress.Limit.Seconds} s)",
                    AgentStopReason.MaxSteps => $"it reached its limit of {maxSteps} steps",
                    _ => "it kept repeating the same call",
                };
                if (unfinished is not null) context.Stats.Count(AgentStats.SubagentUnfinished);

                var report = result.FinalText.Trim();
                if (report.Length == 0 && first) report = history.LastOrDefault(m => m.Role == Roles.Assistant && !string.IsNullOrWhiteSpace(m.Content))?.Content?.Trim() ?? "";
                var errors = progress.Errors == 0 ? "" : $", {progress.Errors} failed tool call{(progress.Errors == 1 ? "" : "s")}";
                var head = $"[subagent {kind.Name}: {result.Steps} step{(result.Steps == 1 ? "" : "s")}{errors}]";
                if (unfinished is not null) head += $"\nNot finished: {unfinished}. What it has so far:";

                // An architect works on what it was given, and a later answer on what was read before. The others have nothing to
                // report before they looked.
                bool unseen = progress.Seen == 0 && !run.HasSeenCode && first && kind != SubagentKind.Architect && report.Length > 0;
                if (unseen)
                {
                    context.Stats.Count(AgentStats.SubagentUnseen);
                    head += $"\nIt has not looked at any code ({(progress.Errors == 0 ? "it called no tool" : "every tool call failed")}), so the report below is a guess. Check it with your own tools before you use it.";
                    unfinished ??= "it did not look at any code, so the report is a guess";
                }

                if (progress.Seen > 0) run.HasSeenCode = true;
                if (report.Length == 0)
                {
                    state = stopped ? SubagentState.Stopped : SubagentState.Failed;
                    unfinished ??= "it gave no report";
                    var rest = changed.Count > 0 ? "Check what it changed, and do the rest yourself." : stopped ? "Do not start it again. Do this part yourself if you need it." : "Do this part yourself.";
                    return (ToolResult.Error($"{head}\nThe subagent gave no report. {rest}{changes}"), false);
                }

                report = Cut(report, Math.Max(500, options.MaxResultChars));
                shown = report;
                state = stopped ? SubagentState.Stopped : unfinished is null ? SubagentState.Done : SubagentState.Unfinished;
                context.Stats.Count(AgentStats.SubagentReportChars, report.Length);
                return (ToolResult.Ok(head + "\n" + report + changes), unfinished is null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                state = SubagentState.Stopped;
                unfinished = "the user stopped it";
                throw;
            }
            catch (Exception ex)
            {
                shown = ex.Message;
                throw;
            }
            finally
            {
                run.End(state, shown, unfinished);
            }
        }

        /// <summary>The task, with what the user asked for: small models leave out why they want to know. A review gets the changes with it.</summary>
        string Request(string task, string? paths, string? changes)
        {
            const int MaxGoal = 500;
            var goal = (_parent.CurrentRequest ?? "").Trim();
            if (goal.Length > MaxGoal) goal = goal.Substring(0, MaxGoal) + "...";
            return (changes is not null ? changes + "\n\n[Your task]\n" : goal.Length == 0 ? "" : $"[For context only, what the user asked the other agent for]\n{goal}\n\n[Your task]\n") + task.Trim() +
                   (paths is null || paths.Trim().Length == 0 ? "" : $"\n\nLook here first: {paths.Trim()}");
        }

        static string Cut(string report, int max)
        {
            if (report.Length <= max) return report;
            int end = report.LastIndexOf('\n', max);
            return report.Substring(0, end > max / 2 ? end : max) + $"\n...[report cut at {max} characters (agent.subagent.maxResultChars)]";
        }

        /// <summary>
        /// The time one question gets. With agent.subagent.timeoutSeconds that is it. Without, it follows from how long the steps
        /// take: a model on a small PC reads for minutes, and stopping it halfway wastes all of them.
        /// </summary>
        internal sealed class TimeLimit
        {
            const int Least = 300, Most = 1800;

            readonly Stopwatch _time = Stopwatch.StartNew();
            readonly CancellationTokenSource _source;
            readonly bool _automatic;
            readonly int _maxSteps;
            double _firstStep;

            public TimeLimit(int? seconds, int maxSteps, CancellationTokenSource source)
            {
                _source = source;
                _maxSteps = maxSteps;
                _automatic = seconds is null;
                Seconds = seconds ?? Most;
                if (Seconds > 0) source.CancelAfter(TimeSpan.FromSeconds(Seconds));
            }

            public int Seconds { get; private set; }

            public void OnStep(int step)
            {
                if (!_automatic) return;
                double now = _time.Elapsed.TotalSeconds;
                if (step <= 1)
                {
                    _firstStep = now;
                    return;
                }

                Seconds = For(_firstStep, (now - _firstStep) / (step - 1), _maxSteps);
                _source.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.001, Seconds - now)));
            }

            /// <summary>Half as much again as all steps would take at this pace, with what was read before the first one.</summary>
            internal static int For(double before, double perStep, int maxSteps) => (int)Math.Min(Most, Math.Max(Least, before + perStep * maxSteps * 1.5));
        }

        /// <summary>
        /// Shows the subagent's calls to the user as notices and its whole conversation to who watches it, and adds its tokens to
        /// the parent's totals.
        /// </summary>
        sealed class Progress : IAgentObserver
        {
            readonly string _prefix;
            readonly AgentSession _parent;
            readonly IAgentObserver _observer;
            readonly SubagentRun _run;
            readonly IAgentObserver _shown;

            public Progress(string prefix, AgentSession parent, IAgentObserver observer, SubagentRun run, TimeLimit limit)
            {
                _prefix = prefix;
                _parent = parent;
                _observer = observer;
                _run = run;
                _shown = run.Shown ?? NullAgentObserver.Instance;
                Limit = limit;
            }

            public TimeLimit Limit { get; }

            public int Errors { get; private set; }

            /// <summary>Tool calls that gave it something.</summary>
            public int Seen { get; private set; }

            public void OnTextDelta(string text) => _shown.OnTextDelta(text);

            public void OnReasoningDelta(string text) => _shown.OnReasoningDelta(text);

            public void OnStepStart(int step)
            {
                Limit.OnStep(step);
                _run.Step();
                _shown.OnStepStart(step);
            }

            public void OnToolCall(ToolCall call, string summary)
            {
                _run.Calls(summary);
                _shown.OnToolCall(call, summary);
                _observer.OnNotice(_prefix + summary);
            }

            public void OnToolResult(ToolCall call, ToolResult result)
            {
                if (result.IsError) Errors++;
                else Seen++;
                _run.Calls("");
                _shown.OnToolResult(call, result);
            }

            public void OnNotice(string message)
            {
                _shown.OnNotice(message);
                _observer.OnNotice(_prefix + message);
            }

            public void OnUsage(TokenUsage usage)
            {
                _run.Uses(usage);
                _shown.OnUsage(usage);
                _parent.AddSubagentUsage(usage);
            }

            public void OnAttachments(IReadOnlyList<AttachedFile> files) => _shown.OnAttachments(files);
        }
    }
}
