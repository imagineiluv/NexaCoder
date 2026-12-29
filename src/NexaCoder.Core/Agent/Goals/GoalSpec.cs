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
        public GoalSpec(string goal, IEnumerable<IGoalCheck> checks) : this(goal, checks, false) { }

        public GoalSpec(string goal, IEnumerable<IGoalCheck> checks, bool persistent)
        {
            Goal = goal.Trim();
            Checks = checks.ToList();
            Persistent = persistent;
        }

        public string Goal { get; }
        public bool Persistent { get; }

        public IReadOnlyList<IGoalCheck> Checks { get; }

        static readonly Regex CheckFlag = new(@"(?:^|\s)--check\s+(?:""(?<text>[^""]*)""|(?<text>.*?))(?=\s+--check\s|\s*$)", RegexOptions.CultureInvariant | RegexOptions.Singleline);

        /// <summary>
        /// Reads "Add cancel to orders --check build --check "test OrderTests"". Throws <see cref="ArgumentException"/>, with a text
        /// for the user, when there is no goal or a check cannot be read.
        /// </summary>
        public static bool HasPersistentFlag(string text)
        {
            text = text.TrimStart();
            const string flag = "--persistent";
            return text.StartsWith(flag, StringComparison.OrdinalIgnoreCase) && (text.Length == flag.Length || char.IsWhiteSpace(text[flag.Length]));
        }

        public static GoalSpec Parse(string text)
        {
            bool persistent = HasPersistentFlag(text);
            if (persistent) text = text.TrimStart().Substring("--persistent".Length).TrimStart();
            int first = -1;
            var checks = new List<IGoalCheck>();
            foreach (Match match in CheckFlag.Matches(text))
            {
                if (first < 0) first = match.Index;
                checks.Add(GoalChecks.Parse(match.Groups["text"].Value));
            }

            return Create(first < 0 ? text : text.Substring(0, first), checks, persistent);
        }

        public static GoalSpec Create(string goal, IReadOnlyList<IGoalCheck> checks) => Create(goal, checks, false);

        public static GoalSpec Create(string goal, IReadOnlyList<IGoalCheck> checks, bool persistent)
        {
            if (string.IsNullOrWhiteSpace(goal)) throw new ArgumentException("Say what the goal is, e.g. /goal Add cancel to OrderService --check build --check \"test OrderTests\"");
            if (checks.Count == 0) throw new ArgumentException("A goal needs at least one check that says when it is reached. " + GoalChecks.Help);
            return new GoalSpec(goal, checks, persistent);
        }

        public GoalSpec With(IGoalCheck check) => new(Goal, Checks.Concat(new[] { check }), Persistent);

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

    /// <summary>Immutable original limits, plus active elapsed time and a persisted reservation.</summary>
    internal sealed class PersistentGoalBudget
    {
        public const int MaxAllowedMinutes = 10080;
        public PersistentGoalBudget(int rounds, int steps, int minutes, int noProgressRounds)
        {
            MaxRounds = rounds; MaxSteps = steps; MaxMinutes = minutes; MaxNoProgressRounds = noProgressRounds;
        }
        public int MaxRounds { get; }
        public int MaxSteps { get; }
        public int MaxMinutes { get; }
        public int MaxNoProgressRounds { get; }
        public int StalledRounds { get; set; }
        public string? LastFailureSignature { get; set; }
        public long UsedMilliseconds { get; set; }
        public bool InFlight { get; set; }
        public long RemainingMilliseconds => (long)MaxMinutes * 60000L - UsedMilliseconds;
        public bool Valid => MaxRounds > 0 && MaxSteps > 0 && MaxMinutes > 0 && MaxMinutes <= MaxAllowedMinutes &&
            UsedMilliseconds >= 0 && UsedMilliseconds <= (long)MaxMinutes * 60000L && MaxNoProgressRounds > 0 &&
            StalledRounds >= 0 && StalledRounds <= MaxNoProgressRounds && (StalledRounds == 0 || LastFailureSignature is not null) &&
            (LastFailureSignature is null || (LastFailureSignature.Length == 64 && LastFailureSignature.All(Uri.IsHexDigit)));
        public bool ValidFor(IReadOnlyList<GoalRound> rounds) => Valid && rounds.Count <= MaxRounds &&
            rounds.All(r => r.Steps >= 0 && r.Tokens >= 0) && rounds.Sum(r => (long)r.Steps) <= MaxSteps;
        public int RemainingSteps(IReadOnlyList<GoalRound> rounds) => (int)Math.Max(0, MaxSteps - rounds.Sum(r => (long)r.Steps));
        public JsonObject ToJson() => new()
        {
            ["version"] = 1, ["maxRounds"] = MaxRounds, ["maxSteps"] = MaxSteps, ["maxMinutes"] = MaxMinutes,
            ["usedMilliseconds"] = UsedMilliseconds, ["inFlight"] = InFlight,
            ["maxNoProgressRounds"] = MaxNoProgressRounds, ["stalledRounds"] = StalledRounds, ["lastFailure"] = LastFailureSignature,
        };
        public static PersistentGoalBudget Read(JsonNode? node)
        {
            try
            {
                if (node is JsonObject o && (int?)o["version"] == 1 && o["inFlight"] is not null && o["usedMilliseconds"] is not null)
                {
                    var budget = new PersistentGoalBudget((int?)o["maxRounds"] ?? 0, (int?)o["maxSteps"] ?? 0, (int?)o["maxMinutes"] ?? 0, (int?)o["maxNoProgressRounds"] ?? 0)
                    {
                        UsedMilliseconds = (long)o["usedMilliseconds"]!, InFlight = (bool)o["inFlight"]!,
                        StalledRounds = (int?)o["stalledRounds"] ?? -1, LastFailureSignature = (string?)o["lastFailure"],
                    };
                    if (budget.Valid) return budget;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException) { }
            return new PersistentGoalBudget(0, 0, 0, 0) { InFlight = true };
        }
    }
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
        internal PersistentGoalBudget? PersistentBudget { get; set; }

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
                return $"[goal] {(PersistentBudget is null ? "" : "Persistent: ")}{goal} (round {Round}/{LastRound}{(LastResult.Length > 0 ? ", last check: " + LastResult : "")})";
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
            if (PersistentBudget is { } budget && budget.ValidFor(Rounds))
                sb.Append($"\nPersistent budget: {Rounds.Count}/{budget.MaxRounds} rounds, {Rounds.Sum(r => (long)r.Steps)}/{budget.MaxSteps} steps, {budget.UsedMilliseconds / 1000.0:0.0}/{budget.MaxMinutes * 60L} active seconds.");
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
            ["persistent"] = PersistentBudget is not null,
            ["persistentBudget"] = PersistentBudget?.ToJson(),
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

            bool marked = false;
            bool validMarker = o["persistent"] is JsonValue marker && marker.TryGetValue<bool>(out marked);
            if (marked || o["persistentBudget"] is not null || (o.ContainsKey("persistent") && !validMarker))
            {
                state.PersistentBudget = PersistentGoalBudget.Read(validMarker && marked ? o["persistentBudget"] : null);
                if (!state.PersistentBudget.ValidFor(state.Rounds) || state.PersistentBudget.InFlight)
                {
                    state.Status = GoalStatus.Stopped;
                    state.Detail = "Persistent goal checkpoint is interrupted or invalid; review the workspace before starting a new goal.";
                }
            }
            state.Round = state.LastRound = state.Rounds.Count;
            return state;
        }
    }
}
