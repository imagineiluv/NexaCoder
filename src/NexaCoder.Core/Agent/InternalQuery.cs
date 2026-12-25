using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A short question NexaCoder itself asks the model, outside the conversation: a verdict, a choice. The answer is a JSON object;
    /// servers with structured output (vLLM, SGLang, llama.cpp) are held to its schema, others are asked for it in words.
    /// </summary>
    internal static class InternalQuery
    {
        /// <summary>The answer, or null when the server failed or no JSON object came back.</summary>
        public static async Task<JsonObject?> AskAsync(ILlmClient llm, AgentSession session, string system, string question, JsonObject schema, CancellationToken cancellationToken)
        {
            var messages = new[]
            {
                ChatMessage.System(system),
                ChatMessage.User(question + "\n\nAnswer only with a JSON object of this schema:\n" + schema.ToJsonString()),
            };

            for (bool held = true; ; held = false)
            {
                ChatResponse response;
                try
                {
                    response = await llm.CompleteAsync(new ChatRequest { Messages = messages, JsonSchema = held ? schema : null }, null, cancellationToken);
                }
                catch (LlmException)
                {
                    return null;
                }

                if (response.Usage is { } usage) session.AddSideUsage(usage);
                var answer = Read(response.Content) ?? Read(response.RawContent ?? "");

                // Held to the schema it wrote blank lines without an end (see RepeatedText): once more, held by the words only.
                if (answer is not null || !held || response.FinishReason != RepeatedText.FinishReason) return answer;
            }
        }

        /// <summary>The answer as text, for what does not go well into JSON (code); null when the server failed or it is empty.</summary>
        /// <param name="failed">Gets the reason when there is no answer.</param>
        public static async Task<string?> AskTextAsync(ILlmClient llm, AgentSession session, string system, string question, CancellationToken cancellationToken, Action<string>? failed = null, bool thinkLess = false)
        {
            ChatResponse response;
            try
            {
                response = await llm.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.System(system), ChatMessage.User(question) }, ThinkLess = thinkLess }, null, cancellationToken);
            }
            catch (LlmException ex)
            {
                failed?.Invoke(ex.Message);
                return null;
            }

            if (response.Usage is { } usage) session.AddSideUsage(usage);
            if (!string.IsNullOrWhiteSpace(response.Content)) return response.Content;
            failed?.Invoke("the answer was empty" + (response.FinishReason is { Length: > 0 } reason ? $" (finish_reason {reason})" : "") + ".");
            return null;
        }

        /// <summary>
        /// Asks up to <paramref name="votes"/> times and returns an answer of the majority, stopping as soon as one is certain.
        /// Without randomness (temperature 0) every answer would be the same, so it asks once.
        /// </summary>
        /// <param name="needMajority">Null when no answer got more than half of the votes, instead of the most frequent one.</param>
        public static async Task<JsonObject?> AskMajorityAsync(ILlmClient llm, AgentSession session, LlmOptions options, int votes, string system, string question, JsonObject schema, Func<JsonObject, string?> vote, CancellationToken cancellationToken, bool needMajority = false)
        {
            if (options.EffectiveSampling().Temperature is 0) votes = 1;
            var answers = new Dictionary<string, (int Count, JsonObject First)>(StringComparer.Ordinal);
            for (int i = 0; i < Math.Max(1, votes); i++)
            {
                var answer = await AskAsync(llm, session, system, question, schema, cancellationToken);
                if (answer is null || vote(answer) is not { } key) continue;
                answers[key] = answers.TryGetValue(key, out var same) ? (same.Count + 1, same.First) : (1, answer);
                if (answers[key].Count > votes / 2) return answers[key].First;
            }

            return answers.Count == 0 || needMajority ? null : answers.Values.OrderByDescending(a => a.Count).First().First;
        }

        static JsonObject? Read(string text)
        {
            int start = text.IndexOf('{'), end = text.LastIndexOf('}');
            if (start < 0 || end < start) return null;
            try
            {
                return CodingAgent.ParseArguments(text.Substring(start, end - start + 1));
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>A boolean that a model without structured output may have written as a string.</summary>
        public static bool? Bool(JsonObject answer, string name) =>
            answer[name]?.ToString().Trim().ToLowerInvariant() switch { "true" or "yes" => true, "false" or "no" => false, _ => null };
    }
}
