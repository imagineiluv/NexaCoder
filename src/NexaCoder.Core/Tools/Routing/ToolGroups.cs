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

        /// <summary>SQL on database files: only with a request that names one, or once one was read. Most requests need none.</summary>
        public const string Data = "data";

        /// <summary>The subagent tool: there only when it is turned on, and then offered with every request.</summary>
        public const string Delegate = "delegate";

        /// <summary>The windows of other programs: there only while /computer is on, and then offered with every request.</summary>
        public const string Screen = "screen";
        public const string McpPrefix = "mcp:";

        /// <summary>Tools of a provider that is not known here.</summary>
        public const string Other = "other";

        static readonly string[] Order = { Core, Refs, Edit, Verify, Shell, Knowledge, Web, Data, Screen, Delegate };

        static readonly Dictionary<string, string> Groups = new(StringComparer.OrdinalIgnoreCase)
        {
            ["batch_read"] = Core, ["clipboard_table_read"] = Core, ["read"] = Core, ["file_info"] = Core, ["glob"] = Core, ["grep"] = Core, ["outline"] = Core, ["find_symbol"] = Core, ["todo_write"] = Core, ["skill"] = Core,
            ["find_references"] = Refs, ["compare_projects"] = Refs,
            ["edit"] = Edit, ["write"] = Edit, ["copy_file"] = Edit, ["replace_symbol"] = Edit, ["rename_symbol"] = Edit, ["move_symbol"] = Edit,
            ["build"] = Verify, ["test"] = Verify, ["changes"] = Verify,
            ["run_command"] = Shell,
            ["wiki_search"] = Knowledge, ["wiki_read"] = Knowledge, ["remember"] = Knowledge,
            ["web_fetch"] = Web, ["web_search"] = Web,
            ["sqlite_query"] = Data, ["sqlite_execute"] = Data,
            ["screen_windows"] = Screen, ["screen_read"] = Screen, ["screen_table"] = Screen, ["screen_look"] = Screen, ["screen_act"] = Screen,
            ["subagent"] = Delegate,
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
