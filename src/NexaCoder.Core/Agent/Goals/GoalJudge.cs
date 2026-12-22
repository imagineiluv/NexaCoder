using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;

namespace NexaCoder.Core.Agent.Goals
{
    /// <summary>
    /// Asks the model about a goal, outside the conversation: which checks fit it, and whether a part of it was forgotten. Small
    /// models judge badly, so this only adds to checks that NexaCoder runs itself.
    /// </summary>
    sealed class GoalJudge
    {
        const int MaxDiffChars = 8000;
        const int MaxAnswerChars = 2000;

        readonly CodingAgent _agent;
        readonly GoalOptions _options;

        public GoalJudge(CodingAgent agent, GoalOptions options)
        {
            _agent = agent;
            _options = options;
        }

        /// <summary>Whether the changes since the goal began do all of it. Null: no usable answer.</summary>
        public async Task<GoalCheckResult?> JudgeAsync(GoalState state, string answer, CancellationToken cancellationToken)
        {
            var schema = Schema(("done", new JsonObject { ["type"] = "boolean" }), ("missing", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }));
            var question = "The goal:\n" + state.Spec.Goal + "\n\nThe changes:\n" + Diffs(state.StartTurn) + "\n\nThe programmer's last answer:\n" + Clip(answer, MaxAnswerChars) +
                           "\n\nIs a part of the goal not done? List only what the goal asks for and the changes do not show, one short item each. Set done to true when nothing is missing.";
            var verdict = await InternalQuery.AskMajorityAsync(_agent.Llm, _agent.Session, _agent.Context.Config.Llm, _options.JudgeVotes,
                "You check whether a programmer did everything that was asked. Do not ask for more than the goal says: no extra tests, comments or style.",
                question, schema, v => InternalQuery.Bool(v, "done")?.ToString(), cancellationToken);
            if (verdict is null) return null;
            if (InternalQuery.Bool(verdict, "done") == true) return new GoalCheckResult(true, "");
            var missing = (verdict["missing"] as JsonArray ?? new JsonArray()).Select(m => m?.ToString().Trim() ?? "").Where(m => m.Length > 0).Take(5).ToList();

            // "Not done" without saying what is left gives the next round nothing to work on.
            return missing.Count == 0 ? null : new GoalCheckResult(false, "still missing: " + string.Join("; ", missing));
        }

        /// <summary>Checks for a goal the user gave without any; none when the repository has nothing to build.</summary>
        public async Task<IReadOnlyList<IGoalCheck>> ProposeAsync(string goal, CancellationToken cancellationToken)
        {
            var build = _agent.Context.Config.Build;
            bool builds = !string.IsNullOrWhiteSpace(build.BuildCommand) || BuildTarget.Find(_agent.Context.Root, null, build.Target, _agent.Context.Walker, out _) is not null;
            if (!builds) return Array.Empty<IGoalCheck>();

            var flag = new JsonObject { ["type"] = "boolean" };
            var answer = await InternalQuery.AskAsync(_agent.Llm, _agent.Session,
                "You choose how to check that a change to a C# repository is finished.",
                "The goal:\n" + goal + "\n\nThe repository always has to build. Do unit tests also have to pass? Set test to true when the goal changes how code behaves or asks for tests. " +
                "test_filter: a test class name, only when the goal names one; otherwise empty, for all tests.",
                Schema(("test", flag), ("test_filter", new JsonObject { ["type"] = "string" })), cancellationToken);
            var checks = new List<IGoalCheck> { GoalChecks.Parse("build") };
            if (answer is not null && InternalQuery.Bool(answer, "test") == true)
            {
                // A filter the model made up would match no test, and the goal could never be reached.
                var filter = answer["test_filter"]?.ToString().Trim() ?? "";
                checks.Add(GoalChecks.Parse(filter.Length > 0 && goal.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ? "test " + filter : "test"));
            }

            return checks;
        }

        static JsonObject Schema(params (string Name, JsonObject Type)[] properties)
        {
            var all = new JsonObject();
            foreach (var (name, type) in properties) all[name] = type;
            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = all,
                ["required"] = new JsonArray(properties.Select(p => (JsonNode?)JsonValue.Create(p.Name)).ToArray()),
                ["additionalProperties"] = false,
            };
        }

        string Diffs(int startTurn)
        {
            var sb = new StringBuilder();
            int omitted = 0;
            foreach (var file in ChangedFile.Since(_agent.Context.Backups, startTurn))
            {
                var display = _agent.Context.Display(file.Target);
                try
                {
                    var diff = file.Diff(display, maxLines: 200).Text.TrimEnd();
                    if (sb.Length + diff.Length > MaxDiffChars) omitted++;
                    else sb.Append(diff).Append('\n');
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    omitted++;
                }
            }

            if (omitted > 0) sb.Append($"... and {omitted} more changed file{(omitted == 1 ? "" : "s")}, not shown: do not call them missing\n");
            return sb.Length == 0 ? "(no file was changed)" : sb.ToString().TrimEnd();
        }

        static string Clip(string text, int max) => text.Length <= max ? text.Trim() : text.Substring(0, max) + "...";
    }
}
