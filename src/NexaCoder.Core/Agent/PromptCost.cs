using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// What every prompt starts with, and what each part of it costs. With a window of 8K tokens, one MCP server that describes
    /// a dozen tools can take a quarter of it, and nothing else shows that.
    /// </summary>
    public static class PromptCost
    {
        /// <param name="instructions">The text of AGENTS.md and the like, which is part of <paramref name="system"/>.</param>
        /// <param name="serverOf">The MCP server a tool is from, or null for a built-in one.</param>
        public static string Describe(string system, string instructions, IReadOnlyList<ToolDefinition> tools, Func<string, string?> serverOf, LlmOptions llm)
        {
            // In text mode the tools are written into the system prompt.
            int toolTokens = TokenEstimator.Estimate(tools);
            int total = TokenEstimator.Estimate(system) + (llm.IsTextToolMode ? 0 : toolTokens);
            int own = instructions.Trim().Length == 0 ? 0 : TokenEstimator.Estimate(instructions);
            int rules = Math.Max(0, TokenEstimator.Estimate(system) - own - (llm.IsTextToolMode ? toolTokens : 0));

            var parts = new List<string> { $"rules and facts about the project ~{rules:N0}" };
            if (own > 0) parts.Add($"your instruction files ~{own:N0}");
            foreach (var group in tools.GroupBy(t => serverOf(t.Name)).OrderBy(g => g.Key is null ? 0 : 1).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                int count = group.Count();
                var name = (group.Key is null ? "built-in tool" : "tool") + (count == 1 ? "" : "s") + (group.Key is null ? "" : " of MCP server " + group.Key);
                parts.Add($"{count} {name} ~{TokenEstimator.Estimate(group.ToList()):N0}");
            }

            int window = llm.ContextWindow;
            var sb = new StringBuilder();
            sb.Append($"Every prompt starts with ~{total:N0} of {window:N0} tokens ({Percent(total, window)}%): ").Append(string.Join(", ", parts)).Append('.');
            if (total * 2 > window)
            {
                sb.Append(" Less than half is left for the work.");
                var advice = new List<string>();
                if (tools.Any(t => serverOf(t.Name) is not null)) advice.Add("name only the tools you need under \"tools\" of the MCP server");
                if (own > window / 20) advice.Add("shorten the instruction files");
                advice.Add("raise llm.contextWindow, on the server too");
                sb.Append(" To get more: ").Append(string.Join("; ", advice)).Append('.');
            }

            return sb.ToString();
        }

        static int Percent(int part, int whole) => whole <= 0 ? 0 : (int)Math.Round(100.0 * part / whole);
    }
}
