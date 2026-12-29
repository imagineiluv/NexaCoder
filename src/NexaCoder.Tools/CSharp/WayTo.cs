using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// For a question that says where it ends ("... until the report goes to the host (TC)"): the shortest calls from what it names to the
    /// code of that end. The list of calls grows around the start, and a class that ten calls lie between is never in it.
    /// </summary>
    internal static class WayTo
    {
        const int MaxCalls = 10;
        const int MaxSeen = 4000;
        const int MaxWays = 3;
        const int MaxAfter = 4; // calls from the end to where it sends

        // "호스트(TC)로", "MES까지", "to the host (TC)", "reaches Mailer"
        static readonly Regex Korean = new(@"(?<w>[A-Za-z][A-Za-z0-9]+|호스트|서버|데이터베이스)(?:\s*\((?<w>[A-Za-z][A-Za-z0-9]+)\))?\s?(?:으로|로(?!그)|까지|에게)", RegexOptions.CultureInvariant);
        static readonly Regex English = new(@"\b(?:to|reach(?:es)?)\s+(?:the\s+)?(?<w>[A-Za-z][A-Za-z0-9]+)(?:\s*\((?<w>[A-Za-z][A-Za-z0-9]+)\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Hump = new(@"[A-Z]+(?![a-z])|[A-Z][a-z0-9]*|[a-z0-9]+", RegexOptions.CultureInvariant);
        static readonly Regex Sends = new(@"^(?:Send|Report|Publish|Post|Emit|Transmit|Notify)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Logs = new(@"^(?:Log|Logger|Logging|Trace|Tracer|Debug)$", RegexOptions.CultureInvariant);

        /// <summary>The words for the end, as they are in names: "Host" and "TC".</summary>
        public static List<string> Ends(string request) => Korean.Matches(request).Cast<Match>().Concat(English.Matches(request).Cast<Match>())
            .SelectMany(m => m.Groups["w"].Captures.Cast<Capture>()).Select(c => c.Value switch { "호스트" => "Host", "서버" => "Server", "데이터베이스" => "Db", var word => word })
            .Where(w => w.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>The ways, shortest first, each from a start to the end and on to where that sends something.</summary>
        public static List<List<CallGraph.Member>> Find(CallGraph graph, IReadOnlyList<CallGraph.Member> starts, IReadOnlyCollection<string> ends, CancellationToken cancellationToken)
        {
            var ways = new List<List<CallGraph.Member>>();
            if (ends.Count == 0) return ways;
            foreach (var start in starts.Where(s => !IsEnd(s)))
            {
                if (ways.Count >= MaxWays) break;
                // One of each branch before a second of the same.
                var found = From(start, IsEnd, MaxCalls, 4 * MaxWays).ToList();
                foreach (var way in found.GroupBy(w => w[w.Count - 2]).SelectMany(g => g.Select((w, i) => (Way: w, Number: i))).OrderBy(w => w.Number).Select(w => w.Way))
                {
                    if (ways.Count >= MaxWays) break;
                    if (ways.Any(w => w[w.Count - 1] == way[way.Count - 1] || way.Skip(1).Take(way.Count - 2).Any(m => w[w.Count - 1] == m))) continue;
                    var on = Sends.IsMatch(way[way.Count - 1].Name) ? null : From(way[way.Count - 1], m => Sends.IsMatch(m.Name), MaxAfter, 1).FirstOrDefault();
                    ways.Add(on is null ? way : way.Concat(on.Skip(1)).ToList());
                }
            }

            return ways;

            bool IsEnd(CallGraph.Member member) => Words(member.Type).Concat(Words(member.Name)).Any(w => ends.Contains(w, StringComparer.OrdinalIgnoreCase));

            IEnumerable<List<CallGraph.Member>> From(CallGraph.Member start, Func<CallGraph.Member, bool> isEnd, int calls, int most)
            {
                var before = new Dictionary<CallGraph.Member, CallGraph.Member?> { [start] = null };
                var now = new List<CallGraph.Member> { start };
                int found = 0;
                for (int i = 0; i < calls && now.Count > 0 && before.Count < MaxSeen; i++)
                {
                    var next = new List<CallGraph.Member>();
                    foreach (var member in now)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        foreach (var target in graph.StepsOf(member).SelectMany(s => graph.BaseFirst(s.To)))
                        {
                            if (before.ContainsKey(target) || graph.IsSingleton(target) || Words(target.Type).Any(w => Logs.IsMatch(w))) continue;
                            before[target] = member;
                            if (!isEnd(target))
                            {
                                next.Add(target);
                                continue;
                            }

                            var way = new List<CallGraph.Member>();
                            for (CallGraph.Member? at = target; at is not null; at = before[at]) way.Insert(0, at);
                            yield return way;
                            if (++found >= most) yield break;
                        }
                    }

                    now = next;
                }
            }
        }

        /// <summary>A line for each way; the place of a method is told once.</summary>
        public static string Render(IReadOnlyList<List<CallGraph.Member>> ways, Func<string, string> display)
        {
            var told = new HashSet<CallGraph.Member>();
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return string.Concat(ways.Select(w => "- the shortest way to where the question ends: " + string.Join(" -> ", w.Select(m => m + (told.Add(m) ? $" ({At(m)})" : ""))) + "\n"));

            string At(CallGraph.Member member)
            {
                var (file, entry) = member.Parts[0];
                return $"{(files.Add(file) ? display(file) : System.IO.Path.GetFileName(file))}:{entry.Line}";
            }
        }

        static IEnumerable<string> Words(string name) => Hump.Matches(name).Cast<Match>().Select(m => m.Value);
    }
}
