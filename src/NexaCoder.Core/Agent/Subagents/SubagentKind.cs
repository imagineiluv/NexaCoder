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

        public static readonly SubagentKind Explore = new("explore", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge }, o => o.Explore,
            "You look things up; you change nothing and build nothing.");

        public static readonly SubagentKind Review = new("review", new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge, ToolGroups.Verify }, o => o.Review,
            "You check work that was done: look at the changes with the changes tool and at the code around them, and build or test when that helps. You change nothing yourself.");

        static readonly SubagentKind[] Known = { Explore, Review };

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

        /// <summary>The parent's tools a subagent of this kind gets: read-only ones of its groups.</summary>
        public ToolRegistry Tools(ToolRegistry parent)
        {
            var tools = new ToolRegistry();
            foreach (var tool in parent.All.Where(t => t.IsReadOnly && _groups.Contains(ToolGroups.Of(t)) && !Never.Contains(t.Name))) tools.Add(tool);
            return tools;
        }
    }
}
