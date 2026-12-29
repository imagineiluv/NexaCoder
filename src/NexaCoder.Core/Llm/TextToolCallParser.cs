using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Recovers tool calls that a model wrote as text instead of using the native tool_calls field:
    /// Hermes/Qwen &lt;tool_call&gt;{json}&lt;/tool_call&gt;, Qwen3-Coder &lt;function=name&gt;&lt;parameter=x&gt;,
    /// GLM's &lt;tool_call&gt;name&lt;arg_key&gt;x&lt;/arg_key&gt;&lt;arg_value&gt;,
    /// DeepSeek V4's &lt;｜DSML｜ invoke name="x"&gt; (a server without its tool call parser), Muse Glimmer's &lt;atem:invoke name="x"&gt;,
    /// and a bare or fenced {"name":..,"arguments":..} object, also after Llama's &lt;|python_tag|&gt;. Only names of known tools
    /// are accepted.
    /// </summary>
    public static class TextToolCallParser
    {
        const RegexOptions Options = RegexOptions.Singleline | RegexOptions.CultureInvariant;

        static readonly Regex ToolCallBlock = new(@"<tool_call>\s*(?<body>.*?)\s*(?:</tool_call>|$)", Options);
        static readonly Regex FunctionBlock = new(@"<function=(?<name>[^>\s]+)>(?<body>.*?)(?:</function>|$)", Options);
        static readonly Regex ParameterBlock = new(@"<parameter=(?<name>[^>\s]+)>(?<value>.*?)</parameter>", Options);
        static readonly Regex GlmCall = new(@"^(?<name>[\w.-]+)\s*(?<arguments>(?:<arg_key>.*)?)$", Options);
        static readonly Regex GlmArgument = new(@"<arg_key>\s*(?<name>.*?)\s*</arg_key>\s*<arg_value>(?<value>.*?)</arg_value>", Options);

        // V4.1 writes "<｜DSML｜ calls>", V4 "<｜DSML｜tool_calls>"; the bars are U+FF5C. The values of string="false" are JSON.
        const string Dsml = @"[｜|]DSML[｜|]\s*";
        const string DsmlCalls = Dsml + "(?:tool_calls|function_calls|calls)>";
        static readonly Regex DsmlWrapper = new("</?" + DsmlCalls, Options);
        static readonly Regex DsmlInvoke = new("<" + Dsml + @"invoke\s+name=""(?<name>[^""]+)""\s*>(?<body>.*?)(?:(?<end></" + Dsml + @"invoke>)|$)", Options);
        static readonly Regex DsmlParameter = new("<" + Dsml + @"parameter\s+name=""(?<name>[^""]+)""(?:\s+string=""(?<string>true|false)"")?\s*>(?<value>.*?)(?:(?<end></" + Dsml + "parameter>)|$)", Options);

        // Muse Glimmer writes a value as it is, but objects and lists as JSON.
        static readonly Regex AtemWrapper = new("</?atem:function_calls>", Options);
        static readonly Regex AtemInvoke = new(@"<atem:invoke\s+name=""(?<name>[^""]+)""\s*>(?<body>.*?)(?:(?<end></atem:invoke>)|$)", Options);
        static readonly Regex AtemParameter = new(@"<atem:parameter\s+name=""(?<name>[^""]+)""\s*>(?<value>.*?)(?:(?<end></atem:parameter>)|$)", Options);

        /// <summary>A whole block of Muse Glimmer's calls, for a regular expression with <see cref="Options"/>.</summary>
        internal const string AtemBlock = "<atem:function_calls>(?:(?!<atem:function_calls>).)*?</atem:function_calls>";

        // {"name": "read", "parameters": {"path": "a.cs"}}, more than one separated by semicolons.
        static readonly Regex LlamaTokens = new(@"<\|(?:python_tag|eom_id|eot_id)\|>", Options);
        static readonly Regex LlamaSeparator = new(@"\}\s*;\s*\{(?=\s*""name"")", Options);

        /// <summary>A whole block of DeepSeek's calls, for a regular expression with <see cref="Options"/>.</summary>
        internal const string DsmlBlock = "<" + DsmlCalls + "(?:(?!<" + DsmlCalls + ").)*?</" + DsmlCalls;

        static readonly Regex CallStart = new(@"^\{\s*""name""\s*:\s*""(?<name>[^""]+)""\s*,\s*""(?:arguments|parameters)""\s*:\s*(?<arguments>\{.*)$", Options);
        static readonly Regex JsonFence = new(@"```(?:json)?\s*(?<body>[\[{].*?[\]}])\s*```", Options);

        public static (string Content, List<ToolCall> Calls) Parse(string content, IReadOnlyCollection<string> toolNames)
        {
            var calls = new List<ToolCall>();
            if (string.IsNullOrWhiteSpace(content) || toolNames.Count == 0) return (content ?? "", calls);
            var names = new HashSet<string>(toolNames, StringComparer.OrdinalIgnoreCase);

            // First: a value stands there as it is, so it may hold what looks like one of the other formats.
            if (content.IndexOf("DSML", StringComparison.Ordinal) >= 0)
            {
                var without = DsmlInvoke.Replace(content, m => TryParseInvoke(m, DsmlParameter, names, calls) ? "" : m.Value);
                if (calls.Count > 0) return (DsmlWrapper.Replace(without, "").Replace("<｜end▁of▁sentence｜>", "").Trim(), calls);
            }

            if (content.IndexOf("<atem:invoke", StringComparison.Ordinal) >= 0)
            {
                var without = AtemInvoke.Replace(content, m => TryParseInvoke(m, AtemParameter, names, calls) ? "" : m.Value);
                if (calls.Count > 0) return (AtemWrapper.Replace(without, "").Trim(), calls);
            }

            if (content.IndexOf("<|python_tag|>", StringComparison.Ordinal) is int tag and >= 0)
            {
                var given = LlamaTokens.Replace(content.Substring(tag), "").Trim();
                if (LlamaSeparator.IsMatch(given)) given = "[" + LlamaSeparator.Replace(given, "},{") + "]";
                if (TryParseJson(given, names, calls)) return (content.Substring(0, tag).Trim(), calls);
            }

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

            return TryParseGlm(trimmed, names, calls) || TryParseJson(trimmed, names, calls);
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

        /// <summary>GLM writes a value as it is, whatever its type; the tool that is called knows what it should be.</summary>
        static bool TryParseGlm(string body, HashSet<string> names, List<ToolCall> calls)
        {
            var call = GlmCall.Match(body);
            if (!call.Success || !names.Contains(call.Groups["name"].Value)) return false;
            var args = new JsonObject();
            var given = call.Groups["arguments"].Value;
            foreach (Match a in GlmArgument.Matches(given)) args[a.Groups["name"].Value] = a.Groups["value"].Value;

            // Cut off within a value: broken JSON, which is refused with the reason.
            bool cutOff = given.LastIndexOf("<arg_value>", StringComparison.Ordinal) > given.LastIndexOf("</arg_value>", StringComparison.Ordinal);
            var text = args.ToJsonString();
            calls.Add(new ToolCall(ToolCallIds.New(), call.Groups["name"].Value, cutOff ? text.Substring(0, text.Length - 1) : text));
            return true;
        }

        static bool TryParseInvoke(Match m, Regex parameter, HashSet<string> names, List<ToolCall> calls)
        {
            var name = ToolRegistry.Strip(m.Groups["name"].Value);
            if (!names.Contains(name)) return false;
            var args = new JsonObject();
            bool cutOff = false;
            foreach (Match p in parameter.Matches(m.Groups["body"].Value))
            {
                var value = p.Groups["value"].Value;
                cutOff |= !p.Groups["end"].Success;
                args[p.Groups["name"].Value] = p.Groups["string"].Value == "false" ? JsonOrText(value) : value;
            }

            // A value without its end is half a file: broken JSON, which is refused with the reason instead of being carried out.
            var text = args.ToJsonString();
            calls.Add(new ToolCall(ToolCallIds.New(), name, cutOff && !m.Groups["end"].Success ? text.Substring(0, text.Length - 1) : text));
            return true;
        }

        static JsonNode? JsonOrText(string value)
        {
            try
            {
                return JsonNode.Parse(value);
            }
            catch (JsonException)
            {
                return JsonValue.Create(value);
            }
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
