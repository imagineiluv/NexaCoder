using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <summary>
    /// subagent: hands a search or a review to an agent with a conversation of its own, so that only its report, and not the
    /// ten files it read, stays in this one.
    /// </summary>
    public sealed class SubagentTool : IObservedTool
    {
        public const string ToolName = "subagent";

        const int SmallModelPerTurn = 2;

        // Every request carries what the own agents are for.
        const int MaxOwn = 8;
        const int MaxOwnDescription = 120;

        readonly SubagentRunner _runner;
        readonly AgentSession _session;
        readonly IReadOnlyList<SubagentKind> _kinds;
        readonly int _perTurn;
        readonly WorkPlaces? _places;
        int _turn;
        int _used;
        Task<bool>? _place;

        /// <summary>Finished explorations of this request, by task and the state of the files.</summary>
        readonly Dictionary<string, ToolResult> _done = new(StringComparer.Ordinal);

        /// <param name="places">Asks the user whether the work goes to a subagent; null: it does.</param>
        /// <param name="own">Agents from files. The model may call those that <see cref="SubagentKind.Allowed"/> leaves.</param>
        public SubagentTool(SubagentRunner runner, AgentSession session, NexaConfig config, WorkPlaces? places = null, IReadOnlyList<SubagentKind>? own = null)
        {
            _runner = runner;
            _session = session;
            _places = places;
            _kinds = SubagentKind.Allowed(config, own?.Take(MaxOwn).ToList());
            _perTurn = Math.Max(1, config.Agent.Subagent.MaxPerTurn);
            if (ModelProfile.For(config).ShortRules) _perTurn = Math.Min(_perTurn, SmallModelPerTurn);
            Parameters = Schema.Object(
                ("task", Schema.String("What to find out and what to report back, complete in itself: the subagent does not see this conversation. E.g. \"Find where Customer.Grade is changed and who calls that code; give path:line for each.\""), true),
                ("kind", Schema.Enum(Kinds(), _kinds.Select(k => k.Name).ToArray()), false),
                ("paths", Schema.String("Files or folders to look at first, separated by commas."), false));
        }

        public string Name => ToolName;

        public string Description =>
            "Give a separate agent a task that needs three or more files to be read, such as finding everything that touches a feature. " +
            "It works on its own and returns a short report with path:line for what it found; what it read does not fill up your context. " +
            "Do not use it to read one file, or for code you are about to edit: you need the exact text yourself. It cannot ask the user.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; }

        string Kinds() => string.Join(" ", new[]
        {
            _kinds.Contains(SubagentKind.Explore) ? "explore (default): search and read." : "",
            _kinds.Contains(SubagentKind.Review) ? "review: check the changes made so far, with build and test." : "",
            _kinds.Contains(SubagentKind.Edit) ? "edit: make one change that is fully described in task." : "",
        }.Concat(_kinds.Where(k => k.Path is not null).Select(k => $"{k.Name}: {(k.Description.Length == 0 ? "an agent of this project" : k.Description.Length > MaxOwnDescription ? k.Description.Substring(0, MaxOwnDescription) + "..." : k.Description).TrimEnd('.')}."))
            .Where(s => s.Length > 0));

        public string Summarize(ToolArgs args)
        {
            var kind = args.GetString("kind") is { Length: > 0 } given ? given : _kinds[0].Name;
            return Summary(kind, args.GetString("task") ?? "");
        }

        internal static string Summary(SubagentKind kind, string task) => Summary(kind.Name, task);

        static string Summary(string kind, string task)
        {
            task = task.Replace("\r", "").Replace('\n', ' ').Trim();
            return $"subagent {kind}: {(task.Length > 80 ? task.Substring(0, 77) + "..." : task)}";
        }

        /// <summary>Only explorations: a review builds, and two builds in one folder disturb each other.</summary>
        public bool CanRunAlongside(ToolArgs args) => KindOf(args)?.Base == SubagentKind.Explore;

        // The tool itself is read-only for routing, but the selected role may be an editor.
        internal bool CanChangeFiles(ToolArgs args) => KindOf(args)?.Base == SubagentKind.Edit;

        /// <summary>The first one when the call names none; null when there is no such kind.</summary>
        SubagentKind? KindOf(ToolArgs args) =>
            args.GetString("kind") is { Length: > 0 } given ? _kinds.FirstOrDefault(k => k.Name.Equals(given.Trim(), StringComparison.OrdinalIgnoreCase)) : _kinds[0];

        /// <summary>
        /// One question for all subagents of a request. None while a goal runs or edits are approved without asking: nobody may be
        /// there to answer it.
        /// </summary>
        Task<bool> InSubagentAsync(SubagentKind kind, string task, ToolContext context, CancellationToken cancellationToken)
        {
            if (_places is null) return Task.FromResult(true);
            if (_places.WouldAsk && (context.Permissions.AutoApprove || _session.Goal is { Status: GoalStatus.Running })) return Task.FromResult(true);
            lock (_done)
            {
                return _place ??= _places.InSubagentAsync(new SubagentOffer(kind, task, "The agent wants to hand a part of this over. A subagent works on its own and brings back a report; what it reads stays out of here.", byModel: true), cancellationToken);
            }
        }

        public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken) =>
            ExecuteAsync(args, context, NullAgentObserver.Instance, cancellationToken);

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var task = args.RequireString("task");
            var kind = KindOf(args);
            if (kind is null) return ToolResult.Error($"There is no subagent of kind '{args.GetString("kind")}'. Use one of: {string.Join(", ", _kinds.Select(k => k.Name))}.");
            if (kind.ChangesFiles && _session.Mode == AgentMode.Plan) return ToolResult.Error($"A subagent of kind {kind.Name} is disabled in plan mode. Describe the change in your plan instead.");

            try
            {
                _runner.Check(kind);
            }
            catch (InvalidOperationException ex)
            {
                return ToolResult.Error(ex.Message);
            }

            // A review looks at what changed, also by building, so it is always run again.
            var paths = args.GetString("paths");
            var key = kind.Base == SubagentKind.Explore ? $"{kind.Name}\n{context.Backups.Version}\n{paths?.Trim()}\n{task.Trim()}" : null;
            lock (_done)
            {
                if (_turn != _session.Turns)
                {
                    _turn = _session.Turns;
                    _used = 0;
                    _place = null;
                    _done.Clear();
                }

                if (key is not null && _done.TryGetValue(key, out var before)) return before with { Output = "[You gave a subagent this same task before; its report again:]\n" + before.Output };
                if (_used >= _perTurn) return ToolResult.Error($"This request already used {_used} subagents, the limit (agent.subagent.maxPerTurn). Do the rest yourself.");
                _used++;
            }

            if (!await InSubagentAsync(kind, task, context, cancellationToken))
            {
                return ToolResult.Ok("The user wants this done here, in this conversation, not by a subagent. Do it yourself with your other tools, and do not call subagent again in this request.");
            }

            var (result, finished) = await _runner.RunAsync(kind, task, paths, context, observer, cancellationToken);
            if (key is not null && finished)
            {
                lock (_done) _done[key] = result;
            }

            return result;
        }
    }
}
