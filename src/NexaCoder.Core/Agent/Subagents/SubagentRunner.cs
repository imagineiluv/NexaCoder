using System;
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

        /// <returns>The tool result, and whether the subagent finished its task.</returns>
        public async Task<(ToolResult Result, bool Finished)> RunAsync(SubagentKind kind, string task, string? paths, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var options = context.Config.Agent.Subagent;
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
            var session = new AgentSession { Mode = _parent.Mode };
            int maxSteps = kind.MaxSteps(options);
            var tools = kind.Tools(_tools).Hide(ModelProfile.For(config).WithoutTools);
            var child = new CodingAgent(_llm, tools, childContext, _prompt.ForSubagent(kind.Rules, config), session, _newLog?.Invoke(), childSteps: maxSteps);
            var progress = new Progress($"[subagent {kind.Name}] ", _parent, observer);
            context.Stats.Count("subagent." + kind.Name);
            int before = context.Backups.Version;

            AgentRunResult run;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (options.TimeoutSeconds > 0) limit.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

                // Only for this call: the value does not flow back to the caller.
                context.Permissions.Asker = "subagent " + kind.Name;
                run = await child.RunChildAsync(kind == SubagentKind.Architect ? task : Request(task, paths), progress, limit.Token);
            }

            cancellationToken.ThrowIfCancellationRequested();
            context.Stats.Count(AgentStats.SubagentSteps, run.Steps);
            var changed = context.Backups.ChangedSince(before).Select(context.Display).ToList();
            var changes = changed.Count == 0 ? "" : $"\n\n[note] It changed: {string.Join(", ", changed)}. Read these files again before you edit them.";
            if (run.Reason == AgentStopReason.Error) return (ToolResult.Error($"The subagent stopped after {run.Steps} step(s): {run.FinalText}{changes}"), false);

            var unfinished = run.Reason switch
            {
                AgentStopReason.Completed => null,
                AgentStopReason.Cancelled => $"it ran out of time ({options.TimeoutSeconds} s)",
                AgentStopReason.MaxSteps => $"it reached its limit of {maxSteps} steps",
                _ => "it kept repeating the same call",
            };
            if (unfinished is not null) context.Stats.Count(AgentStats.SubagentUnfinished);

            var report = run.FinalText.Trim();
            if (report.Length == 0) report = session.History.LastOrDefault(m => m.Role == Roles.Assistant && !string.IsNullOrWhiteSpace(m.Content))?.Content?.Trim() ?? "";
            var errors = progress.Errors == 0 ? "" : $", {progress.Errors} failed tool call{(progress.Errors == 1 ? "" : "s")}";
            var head = $"[subagent {kind.Name}: {run.Steps} step{(run.Steps == 1 ? "" : "s")}{errors}]";
            if (unfinished is not null) head += $"\nNot finished: {unfinished}. What it has so far:";

            // An architect works on what it was given. The others have nothing to report before they looked.
            bool unseen = progress.Seen == 0 && kind != SubagentKind.Architect && report.Length > 0;
            if (unseen)
            {
                context.Stats.Count(AgentStats.SubagentUnseen);
                head += $"\nIt has not looked at any code ({(progress.Errors == 0 ? "it called no tool" : "every tool call failed")}), so the report below is a guess. Check it with your own tools before you use it.";
            }

            if (report.Length == 0) return (ToolResult.Error($"{head}\nThe subagent gave no report. {(changed.Count == 0 ? "Do this part yourself." : "Check what it changed, and do the rest yourself.")}{changes}"), false);
            report = Cut(report, Math.Max(500, options.MaxResultChars));
            context.Stats.Count(AgentStats.SubagentReportChars, report.Length);
            return (ToolResult.Ok(head + "\n" + report + changes), unfinished is null && !unseen);
        }

        /// <summary>The task, with what the user asked for: small models leave out why they want to know.</summary>
        string Request(string task, string? paths)
        {
            const int MaxGoal = 500;
            var goal = (_parent.CurrentRequest ?? "").Trim();
            if (goal.Length > MaxGoal) goal = goal.Substring(0, MaxGoal) + "...";
            return (goal.Length == 0 ? "" : $"[For context only, what the user asked the other agent for]\n{goal}\n\n[Your task]\n") + task.Trim() +
                   (paths is null || paths.Trim().Length == 0 ? "" : $"\n\nLook here first: {paths.Trim()}");
        }

        static string Cut(string report, int max)
        {
            if (report.Length <= max) return report;
            int end = report.LastIndexOf('\n', max);
            return report.Substring(0, end > max / 2 ? end : max) + $"\n...[report cut at {max} characters (agent.subagent.maxResultChars)]";
        }

        /// <summary>Shows the subagent's calls to the user as notices, and adds its tokens to the parent's totals.</summary>
        sealed class Progress : NullAgentObserver
        {
            readonly string _prefix;
            readonly AgentSession _parent;
            readonly IAgentObserver _observer;

            public Progress(string prefix, AgentSession parent, IAgentObserver observer)
            {
                _prefix = prefix;
                _parent = parent;
                _observer = observer;
            }

            public int Errors { get; private set; }

            /// <summary>Tool calls that gave it something.</summary>
            public int Seen { get; private set; }

            public override void OnToolCall(ToolCall call, string summary) => _observer.OnNotice(_prefix + summary);

            public override void OnToolResult(ToolCall call, ToolResult result)
            {
                if (result.IsError) Errors++;
                else Seen++;
            }

            public override void OnNotice(string message) => _observer.OnNotice(_prefix + message);

            public override void OnUsage(TokenUsage usage) => _parent.AddSubagentUsage(usage);
        }
    }
}
