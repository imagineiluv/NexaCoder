using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent.Goals
{
    /// <summary>What the user wants, and the checks that say when it is reached.</summary>
    public sealed class GoalSpec
    {
        public GoalSpec(string goal, IEnumerable<IGoalCheck> checks)
        {
            Goal = goal.Trim();
            Checks = checks.ToList();
        }

        public string Goal { get; }

        public IReadOnlyList<IGoalCheck> Checks { get; }

        static readonly Regex CheckFlag = new(@"(?:^|\s)--check\s+(?:""(?<text>[^""]*)""|(?<text>.*?))(?=\s+--check\s|\s*$)", RegexOptions.CultureInvariant | RegexOptions.Singleline);

        /// <summary>
        /// Reads "Add cancel to orders --check build --check "test OrderTests"". Throws <see cref="ArgumentException"/>, with a text
        /// for the user, when there is no goal or a check cannot be read.
        /// </summary>
        public static GoalSpec Parse(string text)
        {
            int first = -1;
            var checks = new List<IGoalCheck>();
            foreach (Match match in CheckFlag.Matches(text))
            {
                if (first < 0) first = match.Index;
                checks.Add(GoalChecks.Parse(match.Groups["text"].Value));
            }

            return Create(first < 0 ? text : text.Substring(0, first), checks);
        }

        public static GoalSpec Create(string goal, IReadOnlyList<IGoalCheck> checks)
        {
            if (string.IsNullOrWhiteSpace(goal)) throw new ArgumentException("Say what the goal is, e.g. /goal Add cancel to OrderService --check build --check \"test OrderTests\"");
            if (checks.Count == 0) throw new ArgumentException("A goal needs at least one check that says when it is reached. " + GoalChecks.Help);
            return new GoalSpec(goal, checks);
        }

        public GoalSpec With(IGoalCheck check) => new(Goal, Checks.Concat(new[] { check }));

        /// <summary>The checks, one per line, as the user writes them.</summary>
        public string ListChecks() => string.Join("\n", Checks.Select(c => "- " + c.Text));
    }

    public enum GoalStatus
    {
        Running,

        /// <summary>Every check passed.</summary>
        Done,

        /// <summary>The user stopped it, a check could not run, or the server failed.</summary>
        Stopped,

        /// <summary>The same failure came back without any change, or the model said it needs the user.</summary>
        Blocked,

        /// <summary>agent.goal.maxRounds, maxTotalSteps or maxMinutes is used up.</summary>
        LimitReached,
    }

    /// <summary>One round of a goal: one request, and what the checks said after it.</summary>
    public sealed record GoalRound(int Turn, int Steps, long Tokens, int FilesChanged, string Result);

    /// <summary>A goal and how far it came; saved with the session.</summary>
    public sealed class GoalState
    {
        public GoalState(GoalSpec spec, int startTurn)
        {
            Spec = spec;
            StartTurn = startTurn;
        }

        public GoalSpec Spec { get; internal set; }

        /// <summary>The first request (session turn) of the goal; /goal undo goes back to before it.</summary>
        public int StartTurn { get; }

        public GoalStatus Status { get; set; } = GoalStatus.Running;

        /// <summary>Why it is not running any more, for the user.</summary>
        public string Detail { get; set; } = "";

        public List<GoalRound> Rounds { get; } = new();

        /// <summary>The round in progress; one more than the finished ones while it runs.</summary>
        public int Round { get; set; }

        /// <summary>The number of the last round this run may use.</summary>
        public int LastRound { get; set; }

        /// <summary>What the checks said after the last round, on one line.</summary>
        public string LastResult => Rounds.Count == 0 ? "" : Rounds[Rounds.Count - 1].Result;

        /// <summary>"[goal] Add cancel to orders (round 2/5, last check: test failed)", to keep it before the model's eyes.</summary>
        public string Line
        {
            get
            {
                var goal = string.Join(" ", Spec.Goal.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
                if (goal.Length > 200) goal = goal.Substring(0, 197) + "...";
                return $"[goal] {goal} (round {Round}/{LastRound}{(LastResult.Length > 0 ? ", last check: " + LastResult : "")})";
            }
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.Append("Goal: ").Append(Spec.Goal).Append('\n').Append(Spec.ListChecks()).Append('\n');
            sb.Append(Status switch
            {
                GoalStatus.Running => $"Running, round {Round}/{LastRound}.",
                GoalStatus.Done => "Done.",
                GoalStatus.Blocked => "Blocked: ",
                GoalStatus.LimitReached => "Limit reached: ",
                _ => "Stopped: ",
            });
            if (Status != GoalStatus.Running && Status != GoalStatus.Done) sb.Append(Detail);
            for (int i = 0; i < Rounds.Count; i++)
            {
                var r = Rounds[i];
                var cost = $"{r.Steps} steps, {r.Tokens:N0} tokens, {r.FilesChanged} changed file{(r.FilesChanged == 1 ? "" : "s")}";
                sb.Append(r.Result.StartsWith("attempt ", StringComparison.Ordinal) ? $"\n  {r.Result} ({cost})" : $"\n  round {i + 1}: {cost}: {r.Result}");
            }

            return sb.ToString();
        }

        public JsonObject ToJson() => new()
        {
            ["goal"] = Spec.Goal,
            ["checks"] = new JsonArray(Spec.Checks.Select(c => (JsonNode?)JsonValue.Create(c.Text)).ToArray()),
            ["startTurn"] = StartTurn,
            ["status"] = Status.ToString(),
            ["detail"] = Detail,
            ["rounds"] = new JsonArray(Rounds.Select(r => (JsonNode?)new JsonObject
            {
                ["turn"] = r.Turn, ["steps"] = r.Steps, ["tokens"] = r.Tokens, ["files"] = r.FilesChanged, ["result"] = r.Result,
            }).ToArray()),
        };

        /// <summary>Reads a saved goal. One that was running when NexaCoder closed comes back as stopped. Null when it cannot be read.</summary>
        public static GoalState? FromJson(JsonNode? node)
        {
            if (node is not JsonObject o || o["checks"] is not JsonArray checks) return null;
            GoalSpec spec;
            try
            {
                spec = new GoalSpec((string?)o["goal"] ?? "", checks.Select(c => GoalChecks.Parse((string?)c ?? "")));
            }
            catch (ArgumentException)
            {
                return null; // written by a newer version
            }

            var state = new GoalState(spec, (int?)o["startTurn"] ?? 0)
            {
                Status = Enum.TryParse<GoalStatus>((string?)o["status"], out var status) ? status : GoalStatus.Stopped,
                Detail = (string?)o["detail"] ?? "",
            };
            if (state.Status == GoalStatus.Running)
            {
                state.Status = GoalStatus.Stopped;
                state.Detail = "NexaCoder closed while it ran.";
            }

            foreach (var r in (o["rounds"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                state.Rounds.Add(new GoalRound((int?)r["turn"] ?? 0, (int?)r["steps"] ?? 0, (long?)r["tokens"] ?? 0, (int?)r["files"] ?? 0, (string?)r["result"] ?? ""));
            }

            state.Round = state.LastRound = state.Rounds.Count;
            return state;
        }
    }
}
