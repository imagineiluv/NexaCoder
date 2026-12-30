using System;
using System.Collections.Generic;
using System.Linq;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <summary>What a subagent may do. The kind decides its tools, not the router: they are all it ever gets.</summary>
    public sealed class SubagentKind
    {
        // They would write the parent's plan or the project's memory, or go one level deeper.
        static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase) { SubagentTool.ToolName, "todo_write", "remember" };

        public static readonly SubagentKind Explore = new("explore", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge, ToolGroups.Data }, o => o.Explore,
            "You look things up; you change nothing and build nothing.");

        public static readonly SubagentKind Review = new("review", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge, ToolGroups.Verify }, o => o.Review,
            "You check a change that another agent made for the user. Find out whether it really does what the request says; you change nothing yourself.\n" +
            "1. Read the methods and types that the new lines use: what do those do with exactly these values (negative, zero, empty, unknown, the same twice)?\n" +
            "2. Go through the request sentence by sentence. For each one find the line that does it, and follow it with one concrete example.\n" +
            "3. Look for what else has to change with it: other places that keep the same value, other callers. Build or test when reading does not settle it.\n" +
            "Report only what gives a wrong result: file and line, the example values, what comes out, and what was asked for. Style, naming and what might be nicer are no mistakes: leave them out. " +
            "Begin your report with one line: \"WRONG\" when you are sure that something gives a wrong result, or \"OK\".");

        /// <summary>Has to be named in agent.subagent.kinds: a change made from a short task is the riskiest thing to hand over.</summary>
        public static readonly SubagentKind Edit = new("edit", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge, ToolGroups.Edit, ToolGroups.Verify, ToolGroups.Data }, o => o.Edit,
            "You make the one change your task describes and nothing else. Read a file before you edit it, keep to the style around it, then build and fix the errors your change caused. In your last reply say what you changed.");

        /// <summary>Not for the model to call: NexaCoder runs it before a change (agent.architect).</summary>
        internal static readonly SubagentKind Architect = new("architect", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge }, o => o.Architect, Subagents.Architect.Rules);

        static readonly SubagentKind[] Known = { Explore, Review, Edit };

        /// <summary>A window smaller than this has room for less of what an own agent is told.</summary>
        const int SmallWindow = 16384;
        const int MaxRulesSmall = 3000;
        const int MaxRules = 12000;
        const int MostSteps = 100;

        readonly string[] _groups;
        readonly Func<SubagentSteps, int> _steps;
        readonly string _own = "";
        readonly IReadOnlyList<string> _only = Array.Empty<string>();
        readonly int? _ownSteps;

        SubagentKind(string name, string[] groups, Func<SubagentSteps, int> steps, string rules)
        {
            Name = name;
            _groups = groups;
            _steps = steps;
            Rules = rules;
            Base = this;
        }

        SubagentKind(string name, SubagentKind like, string description, string own, string path, IReadOnlyList<string> only, int? steps) : this(name, like._groups, like._steps, like.Rules)
        {
            Base = like;
            Description = description;
            Path = path;
            _own = own;
            _only = only;
            _ownSteps = steps;
        }

        /// <summary>One that a file describes (<see cref="OwnAgents"/>). It can never do more than <paramref name="like"/>.</summary>
        /// <param name="only">Names of tools, to have only these; empty: all that <paramref name="like"/> has.</param>
        internal static SubagentKind Own(string name, SubagentKind like, string description, string text, string path, IReadOnlyList<string> only, int? steps) =>
            new(name, like, description, text, path, only, steps is { } given ? Math.Min(given, MostSteps) : null);

        public string Name { get; }

        /// <summary>What it may do: itself, or the kind that an own agent is made from.</summary>
        public SubagentKind Base { get; }

        /// <summary>What an own agent is for.</summary>
        public string Description { get; } = "";

        /// <summary>The file of an own agent; null for the kinds of NexaCoder.</summary>
        public string? Path { get; }

        public string Rules { get; }

        /// <summary>What it is told about its part. The text of an own agent is cut when it would leave a small window no room for the code.</summary>
        public string RulesFor(NexaConfig config, out bool cut)
        {
            int most = config.Llm.ContextWindow < SmallWindow ? MaxRulesSmall : MaxRules;
            cut = _own.Length > most;
            if (_own.Length == 0) return Rules;
            var text = _own;
            if (cut)
            {
                int line = text.LastIndexOf('\n', most);
                text = text.Substring(0, line > most / 2 ? line : most).TrimEnd();
            }

            return $"{Rules}\n\nYou are the agent \"{Name}\" of this project. This is written for it, and comes before what is said above about the reply:\n{text}";
        }

        public int MaxSteps(SubagentOptions options) => _ownSteps ?? Math.Max(1, _steps(options.MaxSteps));

        public static SubagentKind? Find(string name) => Known.FirstOrDefault(k => k.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>The kinds agent.subagent.kinds allows. A small model only gets explore: it hands over too much as it is.</summary>
        /// <param name="own">Agents from files; they are allowed when they are named there, or the kind they are made from is.</param>
        public static IReadOnlyList<SubagentKind> Allowed(NexaConfig config, IReadOnlyList<SubagentKind>? own = null) =>
            Known.Concat(own ?? Array.Empty<SubagentKind>()).Where(k => config.Agent.Subagent.Kinds.Any(n => Is(k, n) || Is(k.Base, n)))
                .Where(k => k.Base == Explore || !ModelProfile.For(config).ShortRules)
                .ToList();

        static bool Is(SubagentKind kind, string name) => kind.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>The names in agent.subagent.kinds that mean nothing.</summary>
        public static IReadOnlyList<string> Unknown(SubagentOptions options, IReadOnlyList<SubagentKind>? own = null) =>
            options.Kinds.Where(n => Find(n) is null && own?.Any(k => Is(k, n)) != true).ToList();

        /// <summary>Whether NexaCoder has a kind of that name itself.</summary>
        internal static bool IsTaken(string name) => Find(name) is not null || Is(Architect, name);

        /// <summary>Whether it changes files; not in plan mode.</summary>
        public bool ChangesFiles => Base == Edit;

        /// <summary>The names of all kinds, for messages.</summary>
        public static string Names => string.Join(", ", Known.Select(k => k.Name));

        /// <summary>The parent's tools a subagent of this kind gets: those of its groups, only "edit" also ones that change files.</summary>
        public ToolRegistry Tools(ToolRegistry parent)
        {
            var tools = new ToolRegistry();
            var all = parent.All.Where(t => (t.IsReadOnly || ChangesFiles) && _groups.Contains(ToolGroups.Of(t)) && !Never.Contains(t.Name)).ToList();
            foreach (var tool in all.Where(t => _only.Count == 0 || _only.Any(n => ToolRegistry.CanonicalName(n).Equals(t.Name, StringComparison.OrdinalIgnoreCase)))) tools.Add(tool);
            if (_only.Count > 0 && tools.All.Count == 0)
            {
                // To take all of them instead would give it more than its file says.
                throw new InvalidOperationException($"The agent {Name} would have no tool: {Path} names {string.Join(", ", _only)}, and {Base.Name} has {string.Join(", ", all.Select(t => t.Name))}.");
            }

            return tools;
        }
    }
}
