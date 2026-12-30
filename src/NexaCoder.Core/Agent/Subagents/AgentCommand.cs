using System;
using System.Globalization;

namespace NexaCoder.Core.Agent.Subagents
{
    public enum AgentAction
    {
        /// <summary>Show a subagent, or the list.</summary>
        Show,

        /// <summary>Ask one that is done something more.</summary>
        AskMore,

        Start,

        /// <summary>Write the file of a new own agent; its name is the text.</summary>
        New,
    }

    /// <summary>What "/agent ..." asks for, the same in the console and in the desktop app.</summary>
    public sealed class AgentCommand
    {
        public const string Usage =
            "/agent <what to find out>       a subagent looks it up; only its report comes into this conversation\n" +
            "/agent review [what]            a subagent checks the changes made so far, with build and test\n" +
            "/agent edit <change>            a subagent makes one change that is fully described\n" +
            "/agent <number> [question]      show a subagent of this session, or ask it more\n" +
            "/agent new <name>               writes a file for an agent of your own, to be filled in";

        AgentCommand(AgentAction action, int? number, SubagentKind kind, string text)
        {
            Action = action;
            Number = number;
            Kind = kind;
            Text = text;
        }

        public AgentAction Action { get; }

        /// <summary>The subagent it is about; null for a new one, and for all of them.</summary>
        public int? Number { get; }

        /// <summary>For a new one.</summary>
        public SubagentKind Kind { get; }

        /// <summary>The task or the question; empty when there is none.</summary>
        public string Text { get; }

        /// <summary>A new one has to be told what to do. Only a review looks at the changes without being told.</summary>
        public bool LacksTask => Text.Length == 0 && (Action == AgentAction.New || (Action == AgentAction.Start && Kind.Base != SubagentKind.Review));

        /// <summary>What to say when there is no task: for a kind that was named, only that.</summary>
        public string MissingTask(OwnAgents own) =>
            Action == AgentAction.Start && Kind.Path is not null ? $"Say what it has to do: /agent {Kind.Name} <task>{(Kind.Description.Length > 0 ? $"\n{Kind.Name}: {Kind.Description}" : "")}" : UsageWith(own);

        /// <summary>The ways to use it, and the own agents.</summary>
        public static string UsageWith(OwnAgents own) => own.Describe() is { Length: > 0 } described ? Usage + "\n" + described : Usage;

        public static AgentCommand Read(string argument, SubagentRuns runs, OwnAgents? own = null)
        {
            argument = argument.Trim();
            if (argument.Length == 0) return new AgentCommand(AgentAction.Show, null, SubagentKind.Explore, "");
            int space = argument.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
            var word = space < 0 ? argument : argument.Substring(0, space);
            var rest = space < 0 ? "" : argument.Substring(space).Trim();
            if (int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                // "/agent 2 files that differ" is a task as long as there is no second subagent.
                if (rest.Length == 0) return new AgentCommand(AgentAction.Show, number, SubagentKind.Explore, "");
                if (runs.Find(number) is not null) return new AgentCommand(AgentAction.AskMore, number, SubagentKind.Explore, rest);
            }

            // "/agent new orders of today" is a question.
            if (word.Equals(OwnAgents.New, StringComparison.OrdinalIgnoreCase) && rest.IndexOfAny(new[] { ' ', '\t', '\r', '\n' }) < 0) return new AgentCommand(AgentAction.New, null, SubagentKind.Explore, rest);

            return (SubagentKind.Find(word) ?? own?.Find(word)) is { } kind
                ? new AgentCommand(AgentAction.Start, null, kind, rest)
                : new AgentCommand(AgentAction.Start, null, SubagentKind.Explore, argument);
        }
    }
}
