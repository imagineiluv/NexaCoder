using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Cli
{
    /// <summary>
    /// "nexacoder eval --compare before.json after.json": two eval reports side by side. Scores and averages cover the
    /// tasks that are in both reports, so a report of a few tasks can be compared with a full one.
    /// </summary>
    internal static class EvalCompare
    {
        public static int Run(CliOptions options)
        {
            if (options.Arguments.Count != 2) throw new ArgumentException("--compare needs two reports: nexacoder eval --compare before.json after.json");
            Console.WriteLine(Render(Load(options.Arguments[0]), Load(options.Arguments[1])));
            return 0;
        }

        static JsonObject Load(string path)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new ArgumentException($"Report not found: {full}");
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(File.ReadAllText(full));
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"{full} is not valid JSON: {ex.Message}");
            }

            return node is JsonObject report && report["tasks"] is JsonArray ? report : throw new ArgumentException($"{full} is not an eval report (it has no tasks).");
        }

        internal static string Render(JsonObject before, JsonObject after)
        {
            var a = Tasks(before);
            var b = Tasks(after);
            var shared = a.Keys.Where(b.ContainsKey).ToList();
            var sb = new StringBuilder();
            sb.Append("A  ").Append(Describe(before)).Append('\n');
            sb.Append("B  ").Append(Describe(after)).Append("\n\n");

            var names = a.Keys.Concat(b.Keys.Where(k => !a.ContainsKey(k))).ToList();
            int width = Math.Max(4, names.Select(n => n.Length).DefaultIfEmpty(0).Max());
            sb.Append("  ").Append("Task".PadRight(width)).Append("       A       B\n");
            foreach (var name in names)
            {
                double? pa = a.TryGetValue(name, out var ta) ? PassRate(ta) : (double?)null;
                double? pb = b.TryGetValue(name, out var tb) ? PassRate(tb) : (double?)null;
                sb.Append("  ").Append(name.PadRight(width)).Append(Percent(pa)).Append(Percent(pb));
                if (pa is double x && pb is double y && Math.Abs(x - y) > 0.0001) sb.Append(y > x ? "  better" : "  WORSE");
                sb.Append('\n');
            }

            if (shared.Count == 0) return sb.Append("\nThe reports have no task in common.").ToString();

            double scoreA = shared.Average(n => PassRate(a[n])) * 100;
            double scoreB = shared.Average(n => PassRate(b[n])) * 100;
            sb.Append($"\nScore: {Number(scoreA)} -> {Number(scoreB)} ({Signed(scoreB - scoreA)})");
            if (shared.Count < names.Count) sb.Append($", over the {shared.Count} task{(shared.Count == 1 ? "" : "s")} in both reports");
            if (Range(ScoreByRun(shared.Select(n => a[n]))) is { } rangeA && Range(ScoreByRun(shared.Select(n => b[n]))) is { } rangeB)
            {
                sb.Append($"\nScore of each round: A {rangeA}, B {rangeB}");
            }

            sb.Append("\n\n");

            var runsA = shared.SelectMany(n => Runs(a[n])).ToList();
            var runsB = shared.SelectMany(n => Runs(b[n])).ToList();
            var valuesA = Averages(runsA);
            var valuesB = Averages(runsB);
            var rows = valuesA.Keys.Concat(valuesB.Keys.Where(k => !valuesA.ContainsKey(k))).OrderBy(Order).ThenBy(k => k, StringComparer.Ordinal).ToList();
            int rowWidth = Math.Max(11, rows.Select(r => r.Length).DefaultIfEmpty(0).Max());
            sb.Append("  ").Append("Per run".PadRight(rowWidth)).Append("          A          B\n");
            foreach (var row in rows)
            {
                double va = valuesA.TryGetValue(row, out var x) ? x : 0;
                double vb = valuesB.TryGetValue(row, out var y) ? y : 0;
                sb.Append("  ").Append(row.PadRight(rowWidth)).Append(Number(va).PadLeft(11)).Append(Number(vb).PadLeft(11)).Append('\n');
            }

            // Reports from before the counters existed would show zeros that mean "not measured".
            if (runsA.Any(r => r["counters"] is null) || runsB.Any(r => r["counters"] is null))
            {
                sb.Append("\nOne report has no counters (written by an older NexaCoder): its zeros there mean not measured.\n");
            }

            if (Math.Max(1, Value(before["jobs"])) != Math.Max(1, Value(after["jobs"]))) sb.Append("\nThe reports ran a different number of tasks at a time (--jobs), so their seconds cannot be compared.\n");
            if (Math.Min(runsA.Count, runsB.Count) < shared.Count * 3) sb.Append("\nWith fewer than 3 runs per task a difference may be chance; use --repeat 3.\n");
            return sb.ToString().TrimEnd();
        }

        static string Describe(JsonObject report)
        {
            var time = report["time"]?.ToString() ?? "";
            if (DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) time = parsed.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return $"{report["model"]}  {time}  (toolMode {report["toolMode"]}, contextWindow {report["contextWindow"]}, repeat {report["repeat"]}" +
                   (report["thinking"]?.ToString() is { Length: > 0 } thinking && thinking != "always" ? $", thinking {thinking}" : "") +
                   (report["editStyle"]?.ToString() is { Length: > 0 } style && style != "auto" ? $", editStyle {style}" : "") +
                   (report["revertWorseEdits"]?.ToString() == "true" ? ", revertWorseEdits" : "") +
                   (Value(report["requestMapChars"]) > 0 ? $", request map {report["requestMapChars"]}" : "") +
                   (report["recipes"]?.ToString() == "true" ? ", recipes" : "") +
                   (report["skills"]?.ToString() is { Length: > 0 } skills && skills != "on" ? skills == "off" ? ", without skills" : $", skills {skills}" : "") +
                   (report["shortTools"]?.ToString() == "true" ? ", short tool texts" : "") +
                   (report["connectedCode"]?.ToString() == "true" ? ", connected code" : "") +
                   (report["codeFlow"]?.ToString() == "false" ? ", no code flow" : "") +
                   (int.TryParse(report["editVotes"]?.ToString(), out int votes) && votes > 1 ? $", {votes} edit votes" : "") +
                   (report["router"]?.ToString() == "true" ? ", router on" : "") +
                   (report["similarExample"]?.ToString() == "true" ? ", similar example" : "") +
                   (report["pipeline"]?.ToString() is { Length: > 0 } pipeline && pipeline != "off" ? $", pipeline {pipeline}" : "") +
                   (report["architect"]?.ToString() is { Length: > 0 } architect && architect != "off" ? $", architect {architect}" : "") +
                   (report["escalation"]?.ToString() is { Length: > 0 } stronger ? $", escalation to {stronger}" : "") +
                   (report["subagents"]?.ToString() is { Length: > 0 } kinds && kinds != "off" ? $", subagents {kinds}" : "") +
                   (Value(report["goalRounds"]) > 0 ? $", goals of {report["goalRounds"]} rounds" : "") +
                   (Value(report["goalAttempts"]) > 1 ? $", {report["goalAttempts"]} attempts" : "") +
                   (Value(report["jobs"]) > 1 ? $", {report["jobs"]} at a time" : "") +
                   (Value(report["missingRuns"]) > 0 ? $", stopped early, {report["missingRuns"]} runs missing" : "") + ")";
        }

        static Dictionary<string, JsonObject> Tasks(JsonObject report)
        {
            var tasks = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var task in (report["tasks"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (task["task"]?.ToString() is { Length: > 0 } name) tasks[name] = task;
            }

            return tasks;
        }

        static IEnumerable<JsonObject> Runs(JsonObject task) => (task["runs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();

        static double PassRate(JsonObject task)
        {
            var runs = Runs(task).ToList();
            return runs.Count == 0 ? 0 : (double)runs.Count(Passed) / runs.Count;
        }

        static IReadOnlyList<double> ScoreByRun(IEnumerable<JsonObject> tasks)
        {
            var runs = tasks.Select(t => Runs(t).Select(Passed).ToList()).ToList();
            return Enumerable.Range(0, runs.Min(r => r.Count)).Select(i => runs.Average(r => r[i] ? 100.0 : 0)).ToList();
        }

        /// <summary>"60 to 80", or null with fewer than two rounds.</summary>
        internal static string? Range(IReadOnlyList<double> scores) =>
            scores.Count < 2 ? null : $"{Number(scores.Min())} to {Number(scores.Max())}";

        static bool Passed(JsonObject run) => run["pass"] is JsonValue v && v.TryGetValue<bool>(out var pass) && pass;

        static readonly string[] Measures = { "steps", "seconds", "promptTokens", "completionTokens", "toolCalls", "toolErrors", "autoCheckFailures" };

        /// <summary>Not in reports from before they were measured, so they are only shown where they are.</summary>
        static readonly string[] LaterMeasures = { "largestPrompt", "subagentTokens", "rounds" };

        static int Order(string row)
        {
            int i = Array.IndexOf(Measures, row);
            return i >= 0 ? i : Measures.Length;
        }

        /// <summary>The mean per run of every measure, counter and stop reason.</summary>
        static Dictionary<string, double> Averages(IReadOnlyList<JsonObject> runs)
        {
            var sums = new Dictionary<string, double>(StringComparer.Ordinal);
            void Add(string name, double value) => sums[name] = (sums.TryGetValue(name, out var s) ? s : 0) + value;
            foreach (var run in runs)
            {
                foreach (var name in Measures) Add(name, Value(run[name]));
                foreach (var name in LaterMeasures.Where(n => Value(run[n]) > 0)) Add(name, Value(run[name]));
                if (run["stop"]?.ToString() is { Length: > 0 } stop) Add("stop." + stop, 1);
                foreach (var counter in run["counters"] as JsonObject ?? new JsonObject()) Add(counter.Key, Value(counter.Value));
            }

            return sums.ToDictionary(s => s.Key, s => s.Value / Math.Max(1, runs.Count), StringComparer.Ordinal);
        }

        static double Value(JsonNode? node) => node is JsonValue v && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

        static string Percent(double? rate) => (rate is double r ? (r * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "-").PadLeft(8);

        static string Number(double value) => value.ToString(Math.Abs(value) >= 1000 ? "#,0" : "0.##", CultureInfo.InvariantCulture);

        static string Signed(double value) => (value >= 0 ? "+" : "") + Number(value);
    }
}
