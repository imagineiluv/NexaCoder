using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Finds the answer or the tool call in a reply that has only reasoning. It ends up there when the model never closes
    /// its &lt;think&gt; block, or when the server's reasoning parser counts everything before a missing &lt;/think&gt; as reasoning.
    /// Only what is clearly meant is taken: thoughts are full of drafts.
    /// </summary>
    internal static class ReasoningRecovery
    {
        const string Close = "</think>";
        const RegexOptions Options = RegexOptions.Singleline | RegexOptions.CultureInvariant;

        // Complete calls that end the reasoning. An unfinished one, or one the model went on thinking after, is a draft.
        static readonly Regex LastCalls = new(
            @"(?:(?:<tool_call>(?:(?!<tool_call>).)*?</tool_call>|<function=[^>\s]+>(?:(?!<function=).)*?</function>|" + TextToolCallParser.DsmlBlock + "|" + TextToolCallParser.AtemBlock + @")\s*)+\z", Options);

        static readonly Regex AnswerHeading = new(
            @"^[ \t#*]*(?:final answer|최종 답변|최종 답)[ \t*]*[:：][ \t*]*",
            Options | RegexOptions.Multiline | RegexOptions.IgnoreCase);

        /// <summary>The tool calls the reasoning ends with, their text, and the reasoning before them.</summary>
        public static (List<ToolCall> Calls, string Raw, string Reasoning) Calls(string reasoning, IReadOnlyCollection<string> toolNames)
        {
            var none = (new List<ToolCall>(), "", reasoning);
            var match = LastCalls.Match(reasoning);
            if (!match.Success) return none;
            var raw = match.Value.Trim();
            var (rest, calls) = TextToolCallParser.Parse(raw, toolNames);

            // All of it has to be calls of known tools; otherwise it was not meant to run.
            return calls.Count > 0 && rest.Length == 0 ? (calls, raw, reasoning.Substring(0, match.Index).Trim()) : none;
        }

        /// <summary>
        /// The answer in the reasoning, or null: what follows a &lt;/think&gt; or a "Final answer:" heading, or all of it when
        /// <paramref name="thinkingOff"/>, because a model that was told not to think wrote only its answer.
        /// </summary>
        public static (string Answer, string Reasoning)? Answer(string reasoning, bool thinkingOff)
        {
            int close = reasoning.LastIndexOf(Close, StringComparison.Ordinal);
            if (close >= 0)
            {
                var after = reasoning.Substring(close + Close.Length).Trim();
                if (after.Length > 0) return (after, reasoning.Substring(0, close).Trim());
            }

            if (thinkingOff && close < 0) return (reasoning.Trim(), "");
            var heading = AnswerHeading.Matches(reasoning).Cast<Match>().LastOrDefault();
            if (heading is null) return null;
            var answer = reasoning.Substring(heading.Index + heading.Length).Trim();
            return answer.Length > 0 ? (answer, reasoning.Substring(0, heading.Index).Trim()) : null;
        }
    }
}
