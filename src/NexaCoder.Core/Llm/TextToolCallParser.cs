using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Recovers tool calls that a model wrote as text instead of using the native tool_calls field:
    /// Hermes/Qwen &lt;tool_call&gt;{json}&lt;/tool_call&gt;, Qwen3-Coder &lt;function=name&gt;&lt;parameter=x&gt;,
    /// and a bare or fenced {"name":..,"arguments":..} object. Only names of known tools are accepted.
    /// </summary>
    public static class TextToolCallParser
    {
        const RegexOptions Options = RegexOptions.Singleline | RegexOptions.CultureInvariant;

        static readonly Regex ToolCallBlock = new(@"<tool_call>\s*(?<body>.*?)\s*(?:</tool_call>|$)", Options);
        static readonly Regex FunctionBlock = new(@"<function=(?<name>[^>\s]+)>(?<body>.*?)(?:</function>|$)", Options);
        static readonly Regex ParameterBlock = new(@"<parameter=(?<name>[^>\s]+)>(?<value>.*?)</parameter>", Options);
        static readonly Regex CallStart = new(@"^\{\s*""name""\s*:\s*""(?<name>[^""]+)""\s*,\s*""(?:arguments|parameters)""\s*:\s*(?<arguments>\{.*)$", Options);
        static readonly Regex JsonFence = new(@"```(?:json)?\s*(?<body>[\[{].*?[\]}])\s*```", Options);

        public static (string Content, List<ToolCall> Calls) Parse(string content, IReadOnlyCollection<string> toolNames)
        {
            var calls = new List<ToolCall>();
            if (string.IsNullOrWhiteSpace(content) || toolNames.Count == 0) return (content ?? "", calls);
            var names = new HashSet<string>(toolNames, StringComparer.OrdinalIgnoreCase);

            string rest = ToolCallBlock.Replace(content, m =>
                TryParseBody(m.Groups["body"].Value, names, calls)
                || (m.Value.EndsWith("</tool_call>", StringComparison.Ordinal) && TryTakeBroken(m.Groups["body"].Value, names, calls)) ? "" : m.Value);
            rest = FunctionBlock.Replace(rest, m => TryParseFunction(m, names, calls) ? "" : m.Value);

            if (calls.Count == 0)
            {
                rest = JsonFence.Replace(rest, m => TryParseJson(m.Groups["body"].Value, names, calls) ? "" : m.Value);
            }

            if (calls.Count == 0)
            {
                var trimmed = content.Trim();
                if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && TryParseJson(trimmed, names, calls)) rest = "";
            }

            return (rest.Trim(), calls);
        }

        static bool TryParseBody(string body, HashSet<string> names, List<ToolCall> calls)
        {
            var trimmed = body.Trim();
            if (trimmed.StartsWith("<function=", StringComparison.Ordinal))
            {
                bool any = false;
                foreach (Match m in FunctionBlock.Matches(trimmed)) any |= TryParseFunction(m, names, calls);
                return any;
            }

            return TryParseJson(trimmed, names, calls);
        }

        /// <summary>
        /// A complete block whose JSON is broken is a call all the same: its arguments go on as they are, to be repaired by who
        /// knows the tool, or answered with what is wrong. As text it would be taken for the answer, and end the request.
        /// </summary>
        static bool TryTakeBroken(string body, HashSet<string> names, List<ToolCall> calls)
        {
            var m = CallStart.Match(body.Trim());
            if (!m.Success || !names.Contains(m.Groups["name"].Value)) return false;
            calls.Add(new ToolCall(ToolCallIds.New(), m.Groups["name"].Value, m.Groups["arguments"].Value));
            return true;
        }

        static bool TryParseFunction(Match m, HashSet<string> names, List<ToolCall> calls)
        {
            var name = m.Groups["name"].Value.Trim();
            if (!names.Contains(name)) return false;
            var args = new JsonObject();
            foreach (Match p in ParameterBlock.Matches(m.Groups["body"].Value))
            {
                args[p.Groups["name"].Value] = TrimOneNewline(p.Groups["value"].Value);
            }

            calls.Add(new ToolCall(ToolCallIds.New(), name, args.ToJsonString()));
            return true;
        }

        static bool TryParseJson(string json, HashSet<string> names, List<ToolCall> calls)
        {
            JsonNode? node;
            try
            {
                node = LenientJson.Parse(json);
            }
            catch (JsonException)
            {
                return false;
            }

            if (node is JsonArray array)
            {
                bool any = false;
                foreach (var item in array)
                {
                    if (item is JsonObject o) any |= TryAdd(o, names, calls);
                }

                return any;
            }

            return node is JsonObject obj && TryAdd(obj, names, calls);
        }

        static bool TryAdd(JsonObject obj, HashSet<string> names, List<ToolCall> calls)
        {
            var fn = obj["function"] as JsonObject;
            var nameNode = obj["name"] ?? fn?["name"];
            if (nameNode is not JsonValue nv || !nv.TryGetValue<string>(out var name) || !names.Contains(name)) return false;

            var argsNode = obj["arguments"] ?? obj["parameters"] ?? fn?["arguments"] ?? fn?["parameters"];
            string args = argsNode switch
            {
                null => "{}",
                JsonValue sv when sv.TryGetValue<string>(out var s) => s,
                _ => argsNode.ToJsonString(),
            };
            calls.Add(new ToolCall(ToolCallIds.New(), name, args));
            return true;
        }

        static string TrimOneNewline(string s)
        {
            if (s.StartsWith('\n')) s = s.Substring(1);
            if (s.EndsWith('\n')) s = s.Substring(0, s.Length - 1);
            return s;
        }
    }
}
