using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Desktop.Controls;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop.Commands
{
    public sealed class SlashCommand : PromptSuggestion
    {
        public SlashCommand(string name, string description, string shortcut = "", string argument = "")
        {
            Name = name;
            Description = description;
            Shortcut = shortcut;
            Argument = argument;
        }

        /// <summary>"/new".</summary>
        public string Name { get; }

        public override string Description { get; }

        /// <summary>The key that runs it without typing, e.g. "ctrl+n"; empty when there is none.</summary>
        public string Shortcut { get; }

        /// <summary>What it takes after the name, e.g. "[file]"; empty when nothing.</summary>
        public string Argument { get; }

        public override string Usage => Argument.Length == 0 ? Name : Name + " " + Argument;

        public override string Icon => Glyphs.ForCommand(Name);
    }

    /// <summary>The commands typed after '/' in the prompt; the command palette (ctrl+p) lists the same ones.</summary>
    public static class SlashCommands
    {
        public static readonly IReadOnlyList<SlashCommand> All = new[]
        {
            new SlashCommand("/new", "Start a new session (the current one stays saved)", "ctrl+n"),
            new SlashCommand("/sessions", "Switch to a saved session", "ctrl+l"),
            new SlashCommand("/undo", "Take back the last request: its file changes and messages"),
            new SlashCommand("/redo", "Put back what /undo or /revert took back"),
            new SlashCommand("/revert", "Take back the changes to one file, whichever request made them (all: to every file)", argument: "<file>"),
            new SlashCommand("/plan", "Plan agent: read-only, investigates and proposes a plan", "tab"),
            new SlashCommand("/build", "Build agent: edits files and runs commands", "tab"),
            new SlashCommand("/compact", "Summarize the conversation so far, to free context"),
            new SlashCommand("/init", "Have the agent write AGENTS.md: how to build, test and work in this repository"),
            new SlashCommand("/remember", "Add a note to AGENTS.md, which every request reads (--user: for every repository)", argument: "<note>"),
            new SlashCommand("/memory", "What the model saved for later sessions (.nexacoder/memory.md); clear deletes it", argument: "[clear]"),
            new SlashCommand("/skills", "Guides for kinds of code (C#, WPF, Windows Forms, your own) that go with a request"),
            new SlashCommand("/changes", "Show the diffs of the files changed in this session"),
            new SlashCommand("/diff", "Show the diff of one changed file", argument: "<file>"),
            new SlashCommand("/auto", "Auto-approve ordinary edits, builds and tests: on or off", argument: "[on|off]"),
            new SlashCommand("/permissions", "What runs without asking, and what your \"Always\" answers allow here; forget deletes one", argument: "[forget <number|all>]"),
            new SlashCommand("/web", "Let the agent fetch web pages (and search, when web.search is set): on or off", argument: "[on|off]"),
            new SlashCommand("/computer", "Let the agent read the windows of other programs as text: on or off", argument: "[on|off]"),
            new SlashCommand("/model", "Choose the model, from those the server serves", argument: "[name]"),
            new SlashCommand("/output", "The longest reply in tokens (thinking included), for this run; llm.maxOutputTokens in the settings keeps it", argument: "[tokens|default]"),
            new SlashCommand("/open", "Open another project folder", "ctrl+o", "[path]"),
            new SlashCommand("/add-dir", "Open another folder too, such as a second project to compare with; remove closes one", argument: "[path] | remove <path>"),
            new SlashCommand("/attach", "Attach files to the request (or drop them on the window)", "ctrl+u", "[file]"),
            new SlashCommand("/editor", "Choose the editor that opens files at a line: Visual Studio, VS Code...", argument: "[name]"),
            new SlashCommand("/settings", "Edit nexacoder.json next to the program"),
            new SlashCommand("/reload", "Read the settings again and reconnect"),
            new SlashCommand("/status", "Session, model, context use and files"),
            new SlashCommand("/mcp", "MCP servers: their state and tools; start, stop or restart one", argument: "[restart <name>]"),
            new SlashCommand("/tools", "Which tools the last request got; all, ask, change, run or research chooses for the next one", argument: "[kind]"),
            new SlashCommand("/goal", "Go on until every check passes; alone: how far it came", argument: "<what> --check <check> | resume | undo | clear"),
            new SlashCommand("/agent", "Have a subagent look something up or review the changes; only its report comes back. A number shows one", argument: "[review | your own] <task> | <number> [question]"),
            new SlashCommand("/help", "Keys and commands"),
            new SlashCommand("/exit", "Quit (the session stays saved)"),
        };

        static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["/clear"] = "/new",
            ["/agents"] = "/agent",
            ["/resume"] = "/sessions",
            ["/quit"] = "/exit",
            ["/q"] = "/exit",
        };

        /// <summary>The commands that start with what was typed, while only the name is typed ("/ne"); none once there is a space.</summary>
        public static IReadOnlyList<SlashCommand> Suggest(string input)
        {
            if (input.Length == 0 || input[0] != '/' || input.IndexOfAny(new[] { ' ', '\n' }) >= 0) return Array.Empty<SlashCommand>();
            if (KoreanKeys.HasHangul(input)) input = KoreanKeys.ToLatin(input);
            return All.Where(c => c.Name.StartsWith(input, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        /// <summary>"/agent " and at most a part of one more word: the kind of subagent is being chosen.</summary>
        public static bool IsForAgent(string input) => AgentWord.IsMatch(input);

        static readonly Regex AgentWord = new(@"\A/agents? (?<word>\S*)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The subagents that can stand after "/agent ": the own ones first, for nothing else shows their names.</summary>
        public static IReadOnlyList<SlashCommand> SuggestAgents(string input, IReadOnlyList<SubagentKind> own)
        {
            var word = AgentWord.Match(input).Groups["word"].Value;
            return own.Select(a => new SlashCommand("/agent " + a.Name, a.Description.Length > 0 ? a.Description : "Your own agent", argument: "<task>"))
                .Concat(AgentKinds).Where(c => c.Name.StartsWith("/agent " + word, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        static readonly SlashCommand[] AgentKinds =
        {
            new SlashCommand("/agent review", "Checks the changes made so far, with build and test", argument: "[what]"),
            new SlashCommand("/agent edit", "Makes one change that is fully described", argument: "<change>"),
            new SlashCommand("/agent new", "Writes a file for an agent of your own", argument: "<name>"),
        };

        /// <summary>"/diff src/A.cs" → ("/diff", "src/A.cs"); aliases become their command; names are lower case.</summary>
        public static (string Name, string Argument) Split(string input)
        {
            var text = input.Trim();
            int space = text.IndexOfAny(new[] { ' ', '\t', '\n' });
            var name = (space < 0 ? text : text.Substring(0, space)).ToLowerInvariant();
            var argument = space < 0 ? "" : text.Substring(space + 1).Trim();
            if (name.StartsWith("/", StringComparison.Ordinal) && KoreanKeys.HasHangul(name))
            {
                // Typed with the Korean input method on: "/ㅡ체" for "/mcp".
                var typed = KoreanKeys.ToLatin(name).ToLowerInvariant();
                if (Aliases.ContainsKey(typed) || All.Any(c => c.Name == typed)) name = typed;
            }

            return (Aliases.TryGetValue(name, out var canonical) ? canonical : name, argument);
        }
    }
}
