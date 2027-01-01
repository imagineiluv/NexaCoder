using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Tools
{
    /// <summary>
    /// The tools in fewer words, for a small context window (agent.shortTools). The descriptions and parameters of the built-in
    /// tools are some 2,500 tokens, a third of a window of 8k that is then missing for the code the model reads. A parameter that
    /// is left out still works when a model uses it, and error messages name it where it helps.
    /// </summary>
    public static class ShortTools
    {
        /// <summary>With "auto": for windows below this many tokens.</summary>
        public const int SmallWindow = 16384;

        // The parameters in the order they are shown; an empty text: the name says it.
        static readonly Dictionary<string, (string Description, (string Name, string Description)[] Parameters)> Texts = new(StringComparer.Ordinal)
        {
            ["read"] = ("Read a file with line numbers, or list a folder.",
                new[] { ("path", ""), ("offset", "First line."), ("limit", "Number of lines."), ("symbol", "Read only this C# type or \"Type.Member\".") }),
            ["glob"] = ("Find files by name, such as \"*.csproj\" or \"src/**/*Service.cs\".", new[] { ("pattern", ""), ("path", "Folder.") }),
            ["grep"] = ("Search file contents with a .NET regular expression. Returns path:line: text.",
                new[] { ("pattern", ""), ("path", "File or folder."), ("include", "File names, such as \"*.cs\"."), ("ignore_case", "") }),
            ["outline"] = ("List the C# types and members of a file with their lines.", new[] { ("path", "") }),
            ["find_symbol"] = ("Find where a C# type or member is declared.", new[] { ("name", "A type, a member, or \"Type.Member\".") }),
            ["todo_write"] = ("Write the steps of a longer task as a list. Send the whole list again when a step starts or is done.", new[] { ("todos", "") }),
            ["find_references"] = ("Find every use of a C# symbol, resolved by the compiler.",
                new[] { ("name", "A type, a member, or \"Type.Member\"."), ("path", "With line: where the symbol is."), ("line", "") }),
            ["edit"] = ("Replace text in a file you have read.",
                new[] { ("path", ""), ("old_string", "The text to replace, copied exactly, with enough lines to occur only once."), ("new_string", ""), ("replace_all", "Every occurrence.") }),
            ["replace_symbol"] = ("Replace a whole C# method, property or type with new code.",
                new[] { ("path", ""), ("symbol", "\"Type.Member\", or a type."), ("new_code", "The complete new declaration."), ("line", "A line inside it, to pick one overload.") }),
            ["write"] = ("Create a file, or replace all of it.", new[] { ("path", ""), ("content", "The complete file.") }),
            ["rename_symbol"] = ("Rename a C# symbol everywhere it is used, resolved by the compiler.",
                new[] { ("new_name", "Without the type."), ("name", "\"Type.Member\", or a type."), ("path", "With line: where the symbol is."), ("line", "") }),
            ["move_symbol"] = ("Move an existing top-level C# class to a NEW same-directory file; preserve namespace/usings/project item. Never overwrite.",
                new[] { ("path", "Source .cs file."), ("symbol", "Class name."), ("target_path", "New .cs file named after class.") }),
            ["build"] = ("Build the solution, or one project, and list the compiler errors.", new[] { ("project", "") }),
            ["test"] = ("Build and run the tests, and list those that fail.",
                new[] { ("filter", "\"related\" (the tests of the code you changed), or part of the test names. Default: all."), ("project", "") }),
            ["run_command"] = ("Run a command line with cmd.exe, such as git or the program. Not for building, testing or reading files.",
                new[] { ("command", ""), ("workdir", "") }),
        };

        static readonly (string Description, (string Name, string Description)[] Parameters) TableRead =
            ("Read file or folder. TSV/TXT: table cells, scenario evidence or validate_scenario; raw for editing. Follow nextRow with sourceRevision.",
                new[] { ("path", ""), ("offset", "First line/row."), ("limit", "Lines/rows."), ("symbol", "C# Type.Member."),
                    ("view", "table, raw, scenario, validate_scenario; Excel diagram."), ("sourceRevision", "From prior TSV page."),
                    ("sheet", "Excel sheet/range."), ("include_images", ""),
                    ("headerRow", "EQP/HCM/TC labels."), ("profileJson", "Candidate JSON."), ("scenario", "Candidate scenario ID."),
                    ("mode", "Candidate mode ID."), ("participants", "EQP,HCM,TC IDs.") });

        static readonly Regex TableWords = new(@"\b(?:table|tables|tsv|csv|excel|spreadsheet|spreadsheets|clipboard|scenario|scenarios|nextRow|sourceRevision|ClipboardTable|clipboard_table_read)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        static readonly string[] TableMarkers = { ".tsv", ".csv", ".xlsx", ".xlsm", "엑셀", "스프레드시트", "클립보드", "시나리오" };

        /// <summary>Budget the extra read arguments only for a table request or current-turn source evidence.</summary>
        public static bool NeedsTableRead(string? request, IEnumerable<ChatMessage> currentTurnMessages, ToolRegistry registry)
        {
            if (!string.IsNullOrEmpty(request))
            {
                if (TableMarkers.Any(marker => request!.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    request!.IndexOf('\t') >= 0 && (request.IndexOf('\n') >= 0 || request.IndexOf('\r') >= 0)) return true;
                try { if (TableWords.IsMatch(request)) return true; }
                catch (RegexMatchTimeoutException) { }
            }

            const string source = "(logical TSV rows, not physical line numbers) sourceRevision=";
            foreach (var message in currentTurnMessages)
            {
                if (message.Pruned || message.Content is not { } content) continue;
                if (message.Role == Roles.Tool && message.ToolName is { } name && registry.Find(name)?.Name == "read")
                {
                    // The leading header, not arbitrary cell content, signals the resolved table view.
                    int end = content.IndexOf('\n');
                    string firstLine = end >= 0 ? content.Substring(0, end) : content;
                    if (firstLine.IndexOf(source, StringComparison.Ordinal) >= 0) return true;
                }
                if (message.Role == Roles.User && message.Kind == MessageKind.Attachment &&
                    content.IndexOf(source, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>Whether this configuration's model gets the short texts.</summary>
        public static bool IsOn(NexaConfig config) => (config.Agent.ShortTools ?? "").Trim().ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => config.Llm.ContextWindow < SmallWindow,
        };

        /// <summary>The tools as this configuration's model gets them. Tools without a short text (MCP, wiki, web) stay as they are.</summary>
        public static IReadOnlyList<ToolDefinition> Fit(IReadOnlyList<ToolDefinition> tools, NexaConfig config, bool tableRead = false) =>
            IsOn(config) ? tools.Select(tool => Shorten(tool, tableRead)).ToList() : tools;

        internal static ToolDefinition Shorten(ToolDefinition tool, bool tableRead = false)
        {
            if (!Texts.TryGetValue(tool.Name, out var text) || tool.Parameters["properties"] is not JsonObject full) return tool;
            if (tableRead && tool.Name == "read") text = TableRead;
            var properties = new JsonObject();
            foreach (var (name, description) in text.Parameters)
            {
                if (full[name] is not JsonObject schema) continue;
                var copy = (JsonObject)JsonNode.Parse(schema.ToJsonString())!;
                WithoutDescriptions(copy);
                if (description.Length > 0) copy["description"] = description;
                properties[name] = copy;
            }

            var parameters = new JsonObject { ["type"] = "object", ["properties"] = properties };
            if (tool.Parameters["required"] is JsonArray required) parameters["required"] = JsonNode.Parse(required.ToJsonString());
            return tool with { Description = text.Description, Parameters = parameters };
        }

        static void WithoutDescriptions(JsonNode node)
        {
            if (node is not JsonObject o) return;

            // "description" is a text in a schema; as the name of a parameter it is an object.
            if (o["description"] is JsonValue) o.Remove("description");
            foreach (var child in o.Select(p => p.Value).OfType<JsonObject>().ToList()) WithoutDescriptions(child);
        }
    }
}
