using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A small model cannot always write code as a JSON string: where the code itself has quotes in its texts, as when it writes CSV or
    /// builds a command line, it sends the same broken call until it is stopped (23 times in one run). Written as a block of text the
    /// same code has nothing to escape. So the model is asked for the block, and the call is made of it.
    /// </summary>
    public sealed class CodeAsText
    {
        static readonly string[] CodeNames = { "content", "old_string", "new_string", "new_code" };

        readonly string _tool;
        readonly JsonObject _rest;
        readonly string _path;

        CodeAsText(string tool, string path, JsonObject rest)
        {
            _tool = tool;
            _path = path;
            _rest = rest;
        }

        /// <summary>What to ask for instead of a call with these arguments; null when it is no call with code, or when they do not say for which file.</summary>
        public static CodeAsText? For(string tool, string arguments)
        {
            if (tool is not ("write" or "edit" or "replace_symbol")) return null;

            // The code comes last or first. What looks like an argument inside of it is none.
            var code = CodeNames.Select(n => Regex.Match(arguments, "\"" + n + "\"\\s*:", RegexOptions.CultureInvariant)).Where(m => m.Success).Select(m => m.Index).DefaultIfEmpty(arguments.Length).Min();
            var before = arguments.Substring(0, code);
            var rest = new JsonObject();
            foreach (var name in new[] { "path", "symbol", "line" })
            {
                var value = $"\"{name}\"\\s*:\\s*(\"(?:[^\"\\\\\\r\\n]|\\\\.)*\"|\\d+)";
                var match = Regex.Match(before, value, RegexOptions.CultureInvariant);
                if (!match.Success) match = Regex.Match(arguments, ",\\s*" + value + "\\s*\\}+\\s*$", RegexOptions.CultureInvariant);
                if (!match.Success) continue;
                try
                {
                    rest[name] = JsonNode.Parse(match.Groups[1].Value);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            if (rest["path"] is not JsonValue p || !p.TryGetValue(out string? path) || string.IsNullOrWhiteSpace(path)) return null;
            if (tool == "replace_symbol" && rest["symbol"] is null) return null;
            if (tool != "replace_symbol") foreach (var name in new[] { "symbol", "line" }) rest.Remove(name);
            return new CodeAsText(tool, path!, rest);
        }

        /// <summary>What to tell the model.</summary>
        public string Ask => "The quotes in this code keep breaking the JSON of the call. So do not call a tool now: " + (_tool switch
        {
            "write" => $"answer with the complete content of {_path} in one ``` block",
            "edit" => $"answer with two ``` blocks, first the old lines exactly as they are in {_path}, then the lines that replace them",
            _ => $"answer with the complete new code of {_rest["symbol"]} in {_path} in one ``` block",
        }) + ", written as it is in a file, without escapes. NexaCoder makes the call from it.";

        /// <summary>The call that the reply stands for; null when it does not have the blocks, or was cut off.</summary>
        public ToolCall? Read(string reply, bool isCutOff)
        {
            var blocks = Blocks(reply, isCutOff);
            var arguments = (JsonObject)_rest.DeepClone();
            if (_tool == "edit")
            {
                if (blocks.Count != 2) return null;
                arguments["old_string"] = blocks[0];
                arguments["new_string"] = blocks[1];
            }
            else
            {
                if (blocks.Count == 0) return null;

                // The file, and sometimes an example of its use.
                arguments[_tool == "write" ? "content" : "new_code"] = blocks.OrderByDescending(b => b.Length).First() + (_tool == "write" ? "\n" : "");
            }

            return new ToolCall(ToolCallIds.New(), _tool, LenientJson.Write(arguments));
        }

        /// <summary>The text of a reply before its first block.</summary>
        public static string Before(string reply)
        {
            var match = Regex.Match(reply, @"^[ \t]*```", RegexOptions.CultureInvariant | RegexOptions.Multiline);
            return (match.Success ? reply.Substring(0, match.Index) : reply).Trim();
        }

        List<string> Blocks(string reply, bool isCutOff)
        {
            var lines = TextFile.SplitLines(reply.Replace("\r\n", "\n"));
            var fences = Enumerable.Range(0, lines.Count).Where(i => lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)).ToList();
            if (fences.Count % 2 == 1)
            {
                if (isCutOff) return new List<string>();
                fences.Add(lines.Count); // the last one was not closed
            }

            // A Markdown file has blocks of its own.
            if (_tool == "write" && fences.Count > 2 && _path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) fences = new List<int> { fences[0], fences[fences.Count - 1] };
            var blocks = new List<string>();
            for (int i = 0; i + 1 < fences.Count; i += 2)
            {
                var block = string.Join("\n", lines.Skip(fences[i] + 1).Take(fences[i + 1] - fences[i] - 1)).TrimEnd();
                if (block.Trim().Length > 0) blocks.Add(block);
            }

            return blocks;
        }
    }
}
