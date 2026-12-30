using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Shows the model one earlier request like the new one that ended with a passed check, as the order of its tool calls
    /// (agent.similarExample): it gets used to this repository and these tools by example, without training.
    /// </summary>
    public sealed class SimilarExample
    {
        sealed class Example
        {
            public string Request = "";
            public string? Kind;
            public bool FromEval;
            public string Check = "";
            public string Steps = "";
            public HashSet<string> Terms = new();
        }

        const int MaxFiles = 300;
        const long MaxFileBytes = 20 * 1024 * 1024;
        const int MaxSteps = 12;
        const int MinSteps = 2;
        const double MinScore = 0.12;

        static readonly TimeSpan TimeLimit = HintTime.Seconds(3);
        static readonly Regex Latin = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+", RegexOptions.CultureInvariant);
        static readonly Regex Hangul = new(@"[가-힣]{2,}", RegexOptions.CultureInvariant);
        static readonly string[] MainArguments = { "path", "name", "pattern", "filter", "command", "project", "query" };

        readonly string _folder;
        readonly string _session;
        readonly Dictionary<string, (DateTime Written, long Length, List<Example> Examples)> _files = new(PathUtil.Comparer);

        /// <param name="folder">Transcripts: the repository's sessions, or those of passed eval runs.</param>
        /// <param name="session">The id of this session, whose requests the model has before it anyway.</param>
        public SimilarExample(string folder, string session)
        {
            _folder = folder;
            _session = session;
        }

        /// <summary>The note for a request, or null when no earlier one is like it.</summary>
        public string? For(string request)
        {
            Load();
            var kind = Recipes.KindOf(request);
            var terms = Terms(request);
            var all = _files.Values.SelectMany(f => f.Examples).ToList();
            var uses = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var term in all.SelectMany(e => e.Terms)) uses[term] = (uses.TryGetValue(term, out var n) ? n : 0) + 1;
            double Weight(IEnumerable<string> of) => of.Sum(t => Math.Log(1 + (all.Count + 1.0) / (uses.TryGetValue(t, out var n) ? n : 1)));

            Example? best = null;
            double most = MinScore;
            foreach (var e in all)
            {
                if (kind != e.Kind) continue;

                // The same evaluation task again would give its solution away.
                if (e.FromEval && e.Request.Trim() == request.Trim()) continue;
                double union = Weight(e.Terms.Union(terms));
                double score = union == 0 ? 0 : Weight(e.Terms.Intersect(terms)) / union;
                if (score <= most) continue;
                best = e;
                most = score;
            }

            return best is null ? null :
                $"An earlier request like this one, and the steps that led to a result that was checked ({best.Check}). The order may help; its files and names may not be yours:\n" +
                $"Request: {Clip(best.Request, 250)}\n{best.Steps}";
        }

        void Load()
        {
            if (!Directory.Exists(_folder)) return;
            var clock = Stopwatch.StartNew();
            var seen = new HashSet<string>(PathUtil.Comparer);
            foreach (var file in new DirectoryInfo(_folder).GetFiles("*.jsonl").Where(f => f.Length <= MaxFileBytes && !f.Name.StartsWith(_session, StringComparison.OrdinalIgnoreCase) && f.Name.IndexOf(".sub-", StringComparison.OrdinalIgnoreCase) < 0)
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxFiles))
            {
                seen.Add(file.FullName);
                if (_files.TryGetValue(file.FullName, out var known) && known.Written == file.LastWriteTimeUtc && known.Length == file.Length) continue;
                if (clock.Elapsed > TimeLimit) continue; // the rest with the next request
                List<Example> examples;
                try
                {
                    examples = Trajectories.Read(file.FullName).Where(t => t.Passed).Select(From).Where(e => e is not null).Select(e => e!).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
                {
                    examples = new List<Example>(); // no transcript, or damaged
                }

                _files[file.FullName] = (file.LastWriteTimeUtc, file.Length, examples);
            }

            foreach (var gone in _files.Keys.Where(k => !seen.Contains(k)).ToList()) _files.Remove(gone);
        }

        static Example? From(Trajectory t)
        {
            var steps = Steps(t.Messages);
            if (steps.Count < MinSteps || t.Request.StartsWith("[goal]", StringComparison.Ordinal)) return null;
            int goal = t.Request.IndexOf("[goal]", StringComparison.Ordinal);
            var request = goal < 0 ? t.Request : t.Request.Substring(0, goal).Trim();
            return new Example
            {
                Request = request,
                Kind = Recipes.KindOf(request),
                FromEval = t.Task is not null,
                Check = t.Check!,
                Steps = string.Join("\n", steps.Take(MaxSteps).Select((s, i) => $"{i + 1}. {s}")) + (steps.Count > MaxSteps ? $"\n... {steps.Count - MaxSteps} more" : ""),
                Terms = Terms(request),
            };
        }

        /// <summary>The calls that worked, each as the tool and what it was about; the same again at once counts once.</summary>
        static List<string> Steps(IReadOnlyList<ChatMessage> messages)
        {
            var results = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var m in messages.Where(m => m.Role == Roles.Tool && m.ToolCallId is not null)) results[m.ToolCallId!] = m.Content ?? "";
            var steps = new List<string>();
            foreach (var call in messages.Where(m => m.ToolCalls is not null).SelectMany(m => m.ToolCalls!))
            {
                if (call.Name == "todo_write" || !results.TryGetValue(call.Id, out var result)) continue;
                bool failed = result.StartsWith("ERROR", StringComparison.Ordinal);

                // A build or test that failed is a step on the way; a call that went wrong is not.
                bool check = call.Name is "build" or "test";
                if (failed) continue;
                var outcome = "";
                if (check)
                {
                    if (result.IndexOf("FAILED", StringComparison.Ordinal) >= 0) outcome = ": failed";
                    else if (result.IndexOf("succeeded", StringComparison.Ordinal) >= 0 || result.IndexOf("passed", StringComparison.Ordinal) >= 0) outcome = ": passed";
                    else continue; // it did not run
                }

                var step = call.Name + About(call.Arguments) + outcome;
                if (steps.Count == 0 || steps[steps.Count - 1] != step) steps.Add(step);
            }

            return steps;
        }

        static string About(string arguments)
        {
            JsonObject? o;
            try
            {
                o = JsonNode.Parse(arguments) as JsonObject;
            }
            catch (JsonException)
            {
                return "";
            }

            var sb = new StringBuilder();
            foreach (var name in MainArguments.Concat(new[] { "symbol", "new_name" }))
            {
                if (o?[name]?.ToString() is { Length: > 0 } value) sb.Append(sb.Length == 0 ? " " : ", ").Append(name == "path" ? "" : name + " ").Append(Clip(value, 80));
            }

            return sb.ToString();
        }

        static HashSet<string> Terms(string text)
        {
            var terms = new HashSet<string>(Latin.Matches(text).Cast<Match>().Select(m => m.Value.ToLowerInvariant()).Where(w => w.Length > 2), StringComparer.Ordinal);

            // Pairs of letters: "주문을" and "주문이" share the noun.
            foreach (Match m in Hangul.Matches(text))
            {
                for (int i = 0; i + 1 < m.Length; i++) terms.Add(m.Value.Substring(i, 2));
            }

            return terms;
        }

        static string Clip(string text, int max)
        {
            text = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
            return text.Length <= max ? text : text.Substring(0, max - 3) + "...";
        }
    }
}
