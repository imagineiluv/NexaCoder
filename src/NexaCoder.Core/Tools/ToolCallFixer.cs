using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Text;

namespace NexaCoder.Core.Tools
{
    /// <summary>A tool call after <see cref="ToolCallFixer"/>, with what to tell the model about it.</summary>
    public sealed record FixedCall(ToolCall Call, bool NameFixed, bool ArgumentsFixed, bool UnknownArguments, IReadOnlyList<string> Notes)
    {
        /// <summary>What was put right, for the statistics: "read: file_path as path", "tool: findSymbol as find_symbol".</summary>
        public IReadOnlyList<string> Fixes { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Runs calls whose tool or argument names are a little off ("findSymbol", "file_path"), instead of spending a step on
    /// an error. It only renames, only when there is one candidate, and says so under the result.
    /// </summary>
    public static class ToolCallFixer
    {
        static readonly Regex Prefix = new(@"^(?:functions|tools|default_api)[.:/]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex CamelHump = new(@"(?<=[a-z0-9])(?=[A-Z])", RegexOptions.CultureInvariant);

        /// <summary>Other names for an argument, used only for tools that have the argument.</summary>
        static readonly Dictionary<string, string[]> ArgumentAliases = new(StringComparer.Ordinal)
        {
            ["path"] = new[] { "file_path", "filepath", "file", "filename", "file_name", "target_file", "directory", "dir", "folder", "database", "db", "db_path", "database_path" },
            ["old_string"] = new[] { "old_str", "old", "old_text", "search", "find", "original" },
            ["new_string"] = new[] { "new_str", "new", "new_text", "replacement", "replace" },
            ["content"] = new[] { "contents", "text", "file_text", "data", "body", "code" },
            ["new_code"] = new[] { "code", "new_content", "content", "body" },
            ["command"] = new[] { "cmd", "script", "shell_command" },
            ["pattern"] = new[] { "regex", "query", "search", "expression", "glob" },
            ["include"] = new[] { "file_pattern", "files", "glob" },
            ["offset"] = new[] { "start_line", "line_start", "start" },
            ["limit"] = new[] { "lines", "count", "max_lines", "num_lines" },
            ["workdir"] = new[] { "cwd", "working_directory", "dir" },
            ["timeout_seconds"] = new[] { "timeout" },
            ["symbol"] = new[] { "symbol_name", "name" },
            ["name"] = new[] { "symbol_name", "symbol" },
            ["query"] = new[] { "q", "search_query" },
            ["url"] = new[] { "link", "uri" },
            ["sql"] = new[] { "query", "statement", "statements", "command", "script" },
        };

        /// <summary>The call with names put right where that is safe. A call that needs nothing comes back as it was.</summary>
        public static FixedCall Fix(ToolCall call, ToolRegistry tools)
        {
            var notes = new List<string>();
            var fixes = new List<string>();
            var tool = tools.Find(call.Name);
            bool nameFixed = false;
            if (tool is null)
            {
                tool = FindBySpelling(call.Name, tools);
                if (tool is null && Near(call.Name, tools) is { IsReadOnly: true } near) tool = near; // a typo must never change a file
                if (tool is null) return new FixedCall(call, false, false, false, notes);
                nameFixed = true;
                notes.Add($"Ran {tool.Name} for '{call.Name}'.");
                fixes.Add(Brief($"tool: {call.Name} as {tool.Name}"));
            }

            if (call.Name != tool.Name) call = new ToolCall(call.Id, tool.Name, call.Arguments, call.Extra);

            JsonObject args;
            try
            {
                args = Agent.CodingAgent.ParseArguments(call.Arguments);
            }
            catch (JsonException)
            {
                return new FixedCall(call, nameFixed, false, false, notes) { Fixes = fixes }; // the error for bad JSON explains it
            }

            var renamed = FixArguments(tool, args);
            if (renamed.Count > 0)
            {
                fixes.AddRange(renamed.Select(r => Brief($"{tool.Name}: {r}")));
                notes.Add("Read " + string.Join(", ", renamed) + ". Use the names on the right.");
                call = new ToolCall(call.Id, call.Name, args.ToJsonString(), call.Extra);
            }

            // An MCP server gets every argument, so there nothing is ignored.
            var unknown = tool is McpTool || Properties(tool) is not { } known ? new List<string>() : args.Select(a => a.Key).Where(k => !known.ContainsKey(k)).ToList();
            if (unknown.Count > 0)
            {
                notes.Add($"Ignored unknown parameter(s): {string.Join(", ", unknown)}. {tool.Name} takes: {string.Join(", ", Properties(tool)!.Select(p => p.Key))}.");
            }

            return new FixedCall(call, nameFixed, renamed.Count > 0, unknown.Count > 0, notes) { Fixes = fixes };
        }

        /// <summary>
        /// The call with the quotes inside its strings escaped, when the model forgot that and what it meant is certain
        /// (see <see cref="UnescapedQuotes"/>); otherwise null.
        /// </summary>
        public static ToolCall? EscapeQuotes(ToolCall call, ToolRegistry tools)
        {
            try
            {
                LenientJson.ParseObject(call.Arguments);
                return null;
            }
            catch (JsonException)
            {
                if ((tools.Find(call.Name) ?? FindBySpelling(call.Name, tools)) is not { } tool) return null;
                var names = new HashSet<string>(StringComparer.Ordinal);
                AddNames(tool.Parameters, names);
                foreach (var alias in names.Where(ArgumentAliases.ContainsKey).SelectMany(n => ArgumentAliases[n]).ToList()) names.Add(alias);
                return UnescapedQuotes.Repair(call.Arguments, names) is { } args ? new ToolCall(call.Id, call.Name, LenientJson.Write(args), call.Extra) : null;
            }
        }

        /// <summary>The names of every argument in a schema, also of the objects inside it.</summary>
        static void AddNames(JsonNode? schema, HashSet<string> names)
        {
            if (schema is JsonArray list)
            {
                foreach (var item in list) AddNames(item, names);
            }
            else if (schema is JsonObject o)
            {
                foreach (var (key, value) in o)
                {
                    if (key == "properties" && value is JsonObject properties) names.UnionWith(properties.Select(p => p.Key));
                    AddNames(value, names);
                }
            }
        }

        /// <summary>The names come from the model, so they can be anything.</summary>
        static string Brief(string text)
        {
            const int Max = 80;
            text = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            return text.Length > Max ? text.Substring(0, Max) : text;
        }

        /// <summary>For a name that was not run: the tool that was probably meant, or null.</summary>
        public static ITool? Suggest(string name, ToolRegistry tools)
        {
            if (Near(name, tools) is { } near) return near;
            var closest = NameSimilarity.Closest(Normalize(name), tools.All.Select(t => t.Name), max: 1, threshold: 0.6);
            return closest.Count == 0 ? null : tools.Find(closest[0]);
        }

        /// <summary>The same name written another way: "findSymbol", "find-symbol", "default_api.read".</summary>
        static ITool? FindBySpelling(string name, ToolRegistry tools)
        {
            var normalized = Normalize(name);
            return tools.Find(normalized) ?? Single(tools.All.Where(t => Normalize(t.Name) == normalized));
        }

        /// <summary>An MCP tool called without its server's name, or a name one or two letters off, when only one tool fits.</summary>
        static ITool? Near(string name, ToolRegistry tools)
        {
            var normalized = Normalize(name);
            var all = tools.All;
            var mcp = all.OfType<McpTool>().Where(t => Normalize(t.ToolName) == normalized).ToList();
            if (mcp.Count > 0) return Single(mcp);
            int allowed = normalized.Length <= 5 ? 1 : 2;
            return Single(all.Where(t => Math.Abs(t.Name.Length - normalized.Length) <= allowed && NameSimilarity.Distance(Normalize(t.Name), normalized) <= allowed));
        }

        static ITool? Single(IEnumerable<ITool> tools)
        {
            var two = tools.Take(2).ToList();
            return two.Count == 1 ? two[0] : null;
        }

        static string Normalize(string name) =>
            CamelHump.Replace(Prefix.Replace(name.Trim(), ""), "_").Replace('-', '_').ToLowerInvariant();

        static JsonObject? Properties(ITool tool) => tool.Parameters["properties"] as JsonObject;

        /// <summary>Renames arguments in place; returns what was renamed, as "file_path as path".</summary>
        internal static IReadOnlyList<string> FixArguments(ITool tool, JsonObject args)
        {
            if (Properties(tool) is not { } known) return Array.Empty<string>();
            var changes = new List<string>();

            // What an argument of an MCP tool means is known only to its server: there only the spelling is put right.
            bool aliases = tool is not McpTool;
            if (aliases) LineRange(known, args, changes);

            // Again after each round: once "query" is the pattern of grep, "glob" can only be its include.
            while (RenameOnce(known, args, changes, aliases))
            {
            }

            return changes;
        }

        static bool RenameOnce(JsonObject known, JsonObject args, List<string> changes, bool useAliases)
        {
            int before = changes.Count;
            var wanted = new List<(string From, string To)>();
            foreach (var (key, value) in args)
            {
                if (known.ContainsKey(key) || value is null) continue;
                var name = Normalize(key);
                var targets = known.Select(p => p.Key).Where(p => Normalize(p) == name && args[p] is null).ToList();
                if (targets.Count == 0 && useAliases)
                {
                    targets = known.Select(p => p.Key)
                        .Where(p => args[p] is null && ArgumentAliases.TryGetValue(p, out var aliases) && aliases.Contains(name) && Fits(known[p], value))
                        .ToList();
                }

                if (targets.Count == 1) wanted.Add((key, targets[0]));
            }

            // Two arguments that could both be the same one: which was meant is a guess, so leave both.
            foreach (var (from, to) in wanted.Where(w => wanted.Count(o => o.To == w.To) == 1).ToList())
            {
                var value = args[from]!.DeepClone();
                args.Remove(from);
                args[to] = value;
                changes.Add($"{from} as {to}");
            }

            return changes.Count > before;
        }

        /// <summary>start_line and end_line, as other agents' read tools have them, become offset and limit.</summary>
        static void LineRange(JsonObject known, JsonObject args, List<string> changes)
        {
            if (!known.ContainsKey("offset") || !known.ContainsKey("limit") || args["limit"] is not null) return;
            var endKey = args.Select(a => a.Key).FirstOrDefault(k => Normalize(k) is "end_line" or "line_end");
            if (endKey is null || Int(args[endKey]) is not int end) return;
            var startKey = args.Select(a => a.Key).FirstOrDefault(k => Normalize(k) is "start_line" or "line_start") ?? (args["offset"] is null ? null : "offset");
            int start = 1;
            if (startKey is not null)
            {
                if (Int(args[startKey]) is not int given) return;
                start = Math.Max(1, given);
            }

            if (end < start || (startKey is not null && startKey != "offset" && args["offset"] is not null)) return;
            args.Remove(endKey);
            if (startKey is not null) args.Remove(startKey);
            args["offset"] = start;
            args["limit"] = end - start + 1;
            changes.Add((startKey is null || startKey == "offset" ? "" : startKey + " and ") + endKey + " as offset and limit");
        }

        static int? Int(JsonNode? node)
        {
            if (node is not JsonValue v) return null;
            if (v.TryGetValue<int>(out var i)) return i;
            return v.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
        }

        /// <summary>Whether a value can be the argument: "replace": true is not a replacement text.</summary>
        static bool Fits(JsonNode? schema, JsonNode value) => (string?)schema?["type"] switch
        {
            "string" => value is JsonValue v && v.TryGetValue<string>(out _),
            "integer" => Int(value) is not null,
            _ => true,
        };
    }
}
