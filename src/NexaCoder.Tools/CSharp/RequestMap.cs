using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Agent;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The files closest to what a request is about: those that declare what it names, then the ones they use and the ones that
    /// use them, ranked over the graph of "mentions a type of" (a personalized PageRank, as aider's repository map).
    /// </summary>
    internal static class RequestMap
    {
        const string Header = CodingAgent.FilesFound + ", by what uses what (names only; read the code before you change it):";
        const int MaxFiles = 15;
        const int MaxTypes = 2;
        const int MaxMembers = 6;
        const int MaxSources = 5000;

        /// <summary>In a repository this small the type map in the prompt shows everything.</summary>
        const int MinSources = 20;

        const int Rounds = 20;
        const double Damping = 0.85;

        static readonly Regex Word = new(@"[A-Za-z]{4,}", RegexOptions.CultureInvariant);
        static readonly Regex Part = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+", RegexOptions.CultureInvariant);

        static readonly Regex Visible = new(@"^(?:\[.*\]\s*)?(?:public|protected|internal)\b", RegexOptions.CultureInvariant);

        static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
        {
            "this", "that", "with", "from", "when", "what", "where", "which", "should", "would", "there", "then", "have", "does", "into", "only", "also", "make", "show",
            "change", "create", "write", "read", "update", "remove", "delete", "rename", "replace", "implement", "support", "please", "class", "method", "property", "field",
            "interface", "file", "files", "code", "test", "tests", "error", "errors", "build", "return", "returns", "value", "type", "name", "null", "string", "list",
        };

        /// <param name="index">Refreshed for <paramref name="sources"/>.</param>
        /// <param name="named">Files that declare what the request names, or are named in it.</param>
        /// <param name="skip">Files the model has read already.</param>
        /// <returns>Null when nothing in the request points into the code.</returns>
        public static string? Build(SymbolIndex index, IReadOnlyList<string> sources, string request, IReadOnlyCollection<string> named, Func<string, bool> skip, Func<string, string> display, int maxChars, CancellationToken cancellationToken)
        {
            if (sources.Count < MinSources || sources.Count > MaxSources || maxChars <= 0) return null;
            var types = sources.Select(f => index.Entries(f).Where(e => e.IsType).ToList()).ToList();
            var start = Start(sources, types, request, named) ?? StartByMembers(index, sources, request, display);
            if (start is null) return null;

            var users = new Dictionary<string, int>(StringComparer.Ordinal);
            var rank = Rank(index, sources, types, users, start, cancellationToken);
            var sb = new StringBuilder(Header);
            int shown = 0;
            foreach (int i in Enumerable.Range(0, sources.Count).Where(i => rank[i] > 0 && types[i].Count > 0)
                .OrderByDescending(i => rank[i] * (start[i] == 0 && IsAside(display(sources[i])) ? 0.3 : 1)).ThenBy(i => sources[i], StringComparer.OrdinalIgnoreCase))
            {
                if (skip(sources[i])) continue;
                var line = "\n- " + display(sources[i]) + ": " + string.Join("; ", types[i].OrderByDescending(t => users.TryGetValue(t.Name, out var n) ? n : 0).Take(MaxTypes).Select(t => IsAside(display(sources[i])) ? t.Kind + " " + t.Name : Describe(t, index.Entries(sources[i]))));
                if (sb.Length + line.Length > maxChars || shown == MaxFiles) break;
                sb.Append(line);
                shown++;
            }

            return shown == 0 ? null : sb.ToString();
        }

        static double[] Rank(SymbolIndex index, IReadOnlyList<string> sources, List<List<SymbolIndex.Entry>> types, Dictionary<string, int> users, double[] start, CancellationToken cancellationToken)
        {
            var edges = Edges(index, sources, types, users, cancellationToken);
            var rank = Rank(sources.Count, edges, start, cancellationToken);

            // What everything uses is near to every request: weigh against the rank a file has without one.
            var usual = Rank(sources.Count, edges, Enumerable.Repeat(1.0 / sources.Count, sources.Count).ToArray(), cancellationToken);
            for (int i = 0; i < rank.Length; i++) rank[i] /= Math.Sqrt(usual[i] * sources.Count);
            return rank;
        }

        /// <summary>
        /// How close each file is to a request, by the graph and by the words in the names it declares and uses. Null when nothing in the
        /// request points into the code.
        /// </summary>
        internal static double[]? Ranks(SymbolIndex index, IReadOnlyList<string> sources, string request, IReadOnlyCollection<string> named, CancellationToken cancellationToken)
        {
            if (sources.Count == 0) return null;
            var types = sources.Select(f => index.Entries(f).Where(e => e.IsType).ToList()).ToList();
            var start = Start(sources, types, request, named);
            var rank = start is null ? new double[sources.Count] : sources.Count > MaxSources ? start : Rank(index, sources, types, new Dictionary<string, int>(StringComparer.Ordinal), start, cancellationToken);
            double most = rank.Max();
            if (most > 0) for (int i = 0; i < rank.Length; i++) rank[i] /= most;

            var words = Words(request);
            var members = MembersWith(index, sources, words);
            RemoveUsual(words, members);
            var shared = members.Select(m => (double)m.Count(words.Contains)).ToList();
            double mostShared = shared.Max();
            if (mostShared > 0) for (int i = 0; i < rank.Length; i++) rank[i] += shared[i] / mostShared / 2;
            return most > 0 || mostShared > 0 ? rank : null;
        }

        static HashSet<string> Words(string request) =>
            new(Word.Matches(request).Cast<Match>().SelectMany(m => Parts(m.Value)).Where(w => w.Length >= 4 && !Common.Contains(w)), StringComparer.OrdinalIgnoreCase);

        /// <summary>A word half of the files have ("shop" in a shop) says nothing.</summary>
        static void RemoveUsual(HashSet<string> words, List<HashSet<string>> matches)
        {
            foreach (var word in words.ToList())
            {
                int files = matches.Count(m => m.Contains(word));
                if (files == 0 || files > Math.Max(5, matches.Count / 10)) words.Remove(word);
            }
        }

        /// <summary>Where the rank comes from: 10 for a file the request names, 1 for one whose types share a word with it.</summary>
        static double[]? Start(IReadOnlyList<string> sources, List<List<SymbolIndex.Entry>> types, string request, IReadOnlyCollection<string> named)
        {
            var start = new double[sources.Count];
            var words = Words(request);
            var matches = Enumerable.Range(0, sources.Count).Select(i => new HashSet<string>(types[i].SelectMany(t => Parts(t.Name)).Where(words.Contains), StringComparer.OrdinalIgnoreCase)).ToList();
            RemoveUsual(words, matches);
            for (int i = 0; i < sources.Count; i++) start[i] = matches[i].Count(words.Contains) + (named.Contains(sources[i]) ? 10 : 0);
            return Shares(start);
        }

        /// <summary>
        /// For a request that names no type: 1 for each of its words in the members and values a file declares or uses, as "Waiting"
        /// in OrderStatus.Waiting. Without it "orders stay in Waiting" points nowhere, and the model stops at the first file it finds.
        /// </summary>
        static double[]? StartByMembers(SymbolIndex index, IReadOnlyList<string> sources, string request, Func<string, string> display)
        {
            var words = Words(request);
            if (words.Count == 0) return null;
            var matches = MembersWith(index, sources, words);
            RemoveUsual(words, matches);
            return Shares(Enumerable.Range(0, sources.Count).Select(i => matches[i].Count(words.Contains) * (IsAside(display(sources[i])) ? 0.3 : 1)).ToArray());
        }

        static List<HashSet<string>> MembersWith(SymbolIndex index, IReadOnlyList<string> sources, HashSet<string> words) =>
            sources.Select(f => new HashSet<string>(index.Entries(f).Where(e => !e.IsType).Select(e => e.Name).Concat(index.Names(f)).SelectMany(Parts).Where(words.Contains), StringComparer.OrdinalIgnoreCase)).ToList();

        static double[]? Shares(double[] start)
        {
            double all = start.Sum();
            if (all == 0) return null;
            for (int i = 0; i < start.Length; i++) start[i] /= all;
            return start;
        }

        /// <summary>"OrderLines" gives order and line.</summary>
        static IEnumerable<string> Parts(string name) =>
            Part.Matches(name).Cast<Match>().Select(m => m.Value.ToLowerInvariant()).Select(p => p.Length > 4 && p[p.Length - 1] == 's' && p[p.Length - 2] != 's' ? p.Substring(0, p.Length - 1) : p);

        static List<(int To, double Weight)>[] Edges(SymbolIndex index, IReadOnlyList<string> sources, List<List<SymbolIndex.Entry>> types, Dictionary<string, int> users, CancellationToken cancellationToken)
        {
            var declared = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < sources.Count; i++)
            {
                foreach (var name in types[i].Select(t => t.Name).Distinct())
                {
                    if (!declared.TryGetValue(name, out var list)) declared[name] = list = new List<int>();
                    list.Add(i);
                }
            }

            var used = new List<string>[sources.Count];
            for (int i = 0; i < sources.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                used[i] = index.Names(sources[i]).Where(declared.ContainsKey).ToList();
                foreach (var name in used[i]) users[name] = (users.TryGetValue(name, out var n) ? n : 0) + 1;
            }

            var edges = sources.Select(_ => new List<(int, double)>()).ToArray();
            for (int i = 0; i < sources.Count; i++)
            {
                foreach (var name in used[i])
                {
                    // What everything uses ("Result") ties nothing together, and a name many files declare may be any of them.
                    double weight = Math.Log(1 + (double)sources.Count / users[name]) / declared[name].Count;
                    foreach (int to in declared[name].Where(to => to != i))
                    {
                        edges[i].Add((to, weight));
                        edges[to].Add((i, weight / 2));
                    }
                }
            }

            return edges;
        }

        static double[] Rank(int count, List<(int To, double Weight)>[] edges, double[] start, CancellationToken cancellationToken)
        {
            var total = edges.Select(e => e.Sum(x => x.Weight)).ToArray();
            var rank = (double[])start.Clone();
            for (int round = 0; round < Rounds; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = new double[count];
                double lost = 0;
                for (int i = 0; i < count; i++)
                {
                    if (rank[i] == 0) continue;
                    if (total[i] == 0) lost += rank[i];
                    else foreach (var (to, weight) in edges[i]) next[to] += Damping * rank[i] * weight / total[i];
                }

                for (int i = 0; i < count; i++) next[i] += (1 - Damping + Damping * lost) * start[i];
                rank = next;
            }

            return rank;
        }

        internal static bool IsAside(string path) => path.IndexOf("test", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("sample", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>The types of a file with their main members, on one line.</summary>
        internal static string Describe(IReadOnlyList<SymbolIndex.Entry> entries, int maxTypes)
        {
            var types = entries.Where(e => e.IsType).ToList();
            return string.Join("; ", types.Take(maxTypes).Select(t => Describe(t, entries))) + (types.Count > maxTypes ? $"; +{types.Count - maxTypes} types" : "");
        }

        static string Describe(SymbolIndex.Entry type, IReadOnlyList<SymbolIndex.Entry> entries)
        {
            var members = entries.Where(e => e.Kind is "method" or "property" or "event" && (type.Kind == "interface" || Visible.IsMatch(e.Signature)) &&
                                             (e.Container == type.Name || e.Container.EndsWith("." + type.Name, StringComparison.Ordinal)))
                .Select(e => e.Name).Distinct().ToList();
            return type.Kind + " " + type.Name + (members.Count == 0 ? "" : " (" + string.Join(", ", members.Take(MaxMembers)) + (members.Count > MaxMembers ? $", +{members.Count - MaxMembers}" : "") + ")");
        }
    }
}
