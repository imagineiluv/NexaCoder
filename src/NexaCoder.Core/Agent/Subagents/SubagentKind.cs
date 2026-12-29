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
            "You check work that was done: look at the changes with the changes tool and at the code around them, and build or test when that helps. You change nothing yourself.");

        /// <summary>Has to be named in agent.subagent.kinds: a change made from a short task is the riskiest thing to hand over.</summary>
        public static readonly SubagentKind Edit = new("edit", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge, ToolGroups.Edit, ToolGroups.Verify, ToolGroups.Data }, o => o.Edit,
            "You make the one change your task describes and nothing else. Read a file before you edit it, keep to the style around it, then build and fix the errors your change caused. In your last reply say what you changed.");

        /// <summary>Not for the model to call: NexaCoder runs it before a change (agent.architect).</summary>
        internal static readonly SubagentKind Architect = new("architect", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge }, o => o.Architect, Subagents.Architect.Rules);

        static readonly SubagentKind[] Known = { Explore, Review, Edit };

        readonly string[] _groups;
        readonly Func<SubagentSteps, int> _steps;

        SubagentKind(string name, string[] groups, Func<SubagentSteps, int> steps, string rules)
        {
            Name = name;
            _groups = groups;
            _steps = steps;
            Rules = rules;
        }

        public string Name { get; }

        public string Rules { get; }

        public int MaxSteps(SubagentOptions options) => Math.Max(1, _steps(options.MaxSteps));

        public static SubagentKind? Find(string name) => Known.FirstOrDefault(k => k.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>The kinds agent.subagent.kinds allows. A small model only gets explore: it hands over too much as it is.</summary>
        public static IReadOnlyList<SubagentKind> Allowed(NexaConfig config) =>
            Known.Where(k => config.Agent.Subagent.Kinds.Any(n => k.Name.Equals(n.Trim(), StringComparison.OrdinalIgnoreCase)))
                .Where(k => k == Explore || !ModelProfile.For(config).ShortRules)
                .ToList();

        /// <summary>The names in agent.subagent.kinds that mean nothing.</summary>
        public static IReadOnlyList<string> Unknown(SubagentOptions options) => options.Kinds.Where(n => Find(n) is null).ToList();

        /// <summary>Whether it changes files; not in plan mode.</summary>
        public bool ChangesFiles => this == Edit;

        /// <summary>The names of all kinds, for messages.</summary>
        public static string Names => string.Join(", ", Known.Select(k => k.Name));

        /// <summary>The parent's tools a subagent of this kind gets: those of its groups, only "edit" also ones that change files.</summary>
        public ToolRegistry Tools(ToolRegistry parent)
        {
            var tools = new ToolRegistry();
            foreach (var tool in parent.All.Where(t => (t.IsReadOnly || ChangesFiles) && _groups.Contains(ToolGroups.Of(t)) && !Never.Contains(t.Name))) tools.Add(tool);
            return tools;
        }
    }
}
