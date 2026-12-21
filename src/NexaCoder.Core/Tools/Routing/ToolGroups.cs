using System;
using System.Collections.Generic;
using System.Linq;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Core.Tools.Routing
{
    /// <summary>
    /// Which tools belong together, and the order they are sent in: the ones every request needs first, so tool lists that
    /// differ still start the same and the server can reuse that much of its prompt cache.
    /// </summary>
    public static class ToolGroups
    {
        public const string Core = "core";
        public const string Refs = "refs";
        public const string Edit = "edit";
        public const string Verify = "verify";
        public const string Shell = "shell";
        public const string Knowledge = "knowledge";
        public const string Web = "web";
        public const string McpPrefix = "mcp:";

        /// <summary>Tools of a provider that is not known here.</summary>
        public const string Other = "other";

        static readonly string[] Order = { Core, Refs, Edit, Verify, Shell, Knowledge, Web };

        static readonly Dictionary<string, string> Groups = new(StringComparer.OrdinalIgnoreCase)
        {
            ["read"] = Core, ["glob"] = Core, ["grep"] = Core, ["outline"] = Core, ["find_symbol"] = Core, ["todo_write"] = Core,
            ["find_references"] = Refs,
            ["edit"] = Edit, ["write"] = Edit, ["replace_symbol"] = Edit,
            ["build"] = Verify, ["test"] = Verify, ["changes"] = Verify,
            ["run_command"] = Shell,
            ["wiki_search"] = Knowledge, ["wiki_read"] = Knowledge, ["remember"] = Knowledge,
            ["web_fetch"] = Web, ["web_search"] = Web,
        };

        public static string Of(ITool tool) =>
            tool is McpTool mcp ? McpPrefix + mcp.ServerName : Groups.TryGetValue(tool.Name, out var group) ? group : Other;

        /// <summary>The tools by group; within a group they keep their order.</summary>
        public static IReadOnlyList<ITool> Sort(IEnumerable<ITool> tools) => tools.OrderBy(Rank).ToList();

        static int Rank(ITool tool)
        {
            int rank = Array.IndexOf(Order, Of(tool));
            return rank >= 0 ? rank : tool is McpTool ? Order.Length : Order.Length + 1;
        }
    }
}
