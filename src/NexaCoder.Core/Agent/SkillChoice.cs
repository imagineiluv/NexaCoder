using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Which skills a request is about, when their descriptions share no word with it: "설비에서 온도를 읽는 코드" and "reads from a PLC". Among
    /// its tools a small model does not see that it should open one; asked for nothing else, an 8B model chose right for 15 of 16 requests.
    /// </summary>
    static class SkillChoice
    {
        const int MaxSkills = 20;
        const int MaxChosen = 2;
        const int MaxDescription = 200;
        const int MaxRequest = 1500;
        const string SystemPrompt = "You choose which guides a programmer has to read before a change. Most changes need none.";

        /// <summary>The names, none when nothing fits or the server did not answer.</summary>
        public static async Task<IReadOnlyList<string>> AskAsync(ILlmClient llm, AgentSession session, string request, IReadOnlyList<Skill> skills, CancellationToken cancellationToken)
        {
            skills = skills.Take(MaxSkills).ToList();
            var names = new JsonArray();
            foreach (var skill in skills) names.Add((JsonNode)skill.Name);
            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["skills"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = names }, ["maxItems"] = MaxChosen },
                },
                ["required"] = new JsonArray("skills"),
                ["additionalProperties"] = false,
            };
            var question = "The guides:\n" + string.Join("\n", skills.Select(s => $"- {s.Name}: {Clip(s.Description, MaxDescription)}")) + "\n\nThe request:\n" + Clip(request.Trim(), MaxRequest) +
                           "\n\nWhich of the guides are about what is changed here? Name one only when its description fits the request; an empty list when none does.";
            var answer = await InternalQuery.AskAsync(llm, session, SystemPrompt, question, schema, cancellationToken);
            if (answer?["skills"] is not JsonArray chosen) return Array.Empty<string>();
            return chosen.Select(c => c?.ToString() ?? "").Where(c => skills.Any(s => s.Name.Equals(c, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxChosen).ToList();
        }

        static string Clip(string text, int length) => text.Length <= length ? text : text.Substring(0, length).TrimEnd() + "...";
    }
}
