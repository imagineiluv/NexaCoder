using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Agent;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What follows from the code a request names, as an indented list: calls, events, handlers and threads, in the order they are written.
    /// It grows where it is nearest to the request, so that with little room the whole chain is there rather than every detail of its beginning.
    /// </summary>
    internal sealed class FlowTree
    {
        const int MaxNodes = 90;
        const int MaxCallers = 6;
        const int MaxBehind = 4; // classes behind an interface that are followed; the others are named on one line
        const int MaxTogether = 5; // methods connected to one event; with more they are named on one line, and not followed
        const int MaxNamed = 12;
        const int MaxCalls = 3;  // so many calls away from the request, or from an event that leads on from it
        const int MaxDepth = 16;

        // An event joins two classes that do not know each other: the one thing that reading on from a file does not show. A method of
        // the same class is mostly a part of the one that calls it.
        const double EventCost = 0.25;
        const double OwnCost = 0.4;
        const double CallCost = 1;

        readonly CallGraph _graph;
        readonly Func<string, string> _display;
        readonly Func<CallGraph.Member, string?> _inXaml;
        readonly CancellationToken _cancellationToken;
        readonly HashSet<CallGraph.Member> _seen;
        readonly List<Node> _roots = new();
        readonly List<(CallGraph.Member Member, double Cost)> _order = new();

        /// <param name="inXaml">Which elements of a view name the method, null when none do.</param>
        public FlowTree(CallGraph graph, IReadOnlyList<CallGraph.Member> starts, Func<string, string> display, Func<CallGraph.Member, string?> inXaml, int maxTokens, CancellationToken cancellationToken)
        {
            _graph = graph;
            _display = display;
            _inXaml = inXaml;
            _cancellationToken = cancellationToken;
            _seen = new HashSet<CallGraph.Member>(starts);
            Grow(starts, maxTokens);
        }

        /// <summary>What the request names leads to and what leads to it, nearest first: the order in which the code is worth reading.</summary>
        public IReadOnlyList<CallGraph.Member> Order => _order.OrderBy(o => o.Cost).Select(o => o.Member).Distinct().ToList();

        /// <summary>Something was left out.</summary>
        public bool Cut { get; private set; }

        public int Count => _roots.Count;

        sealed class Node
        {
            public Node(string text, double cost, CallGraph.Member? member)
            {
                Text = text;
                Cost = cost;
                Member = member;
            }

            public string Text { get; }
            public double Cost { get; }

            /// <summary>Calls since the request or the last event, and steps since the request.</summary>
            public int Calls { get; set; }
            public int Depth { get; set; }

            /// <summary>Followed further; null when the line only tells.</summary>
            public CallGraph.Member? Member { get; }
            public List<Node> Children { get; } = new();
            public bool Shown { get; set; }
        }

        void Grow(IReadOnlyList<CallGraph.Member> starts, int maxTokens)
        {
            var open = new List<Node>();
            foreach (var start in starts)
            {
                var root = new Node(Named(start) + States(start), 0, start);
                root.Children.AddRange(Callers(start, starts).Select(c => new Node(c, 0.1, null)));
                _roots.Add(root);
                open.Add(root);
                open.AddRange(root.Children);
            }

            int used = 0, count = 0;
            while (open.Count > 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var node = open.OrderBy(n => n.Cost).First();
                open.Remove(node);
                used += TokenEstimator.Estimate(Place.Replace(node.Text, "$1.cs:123")) + 3;
                if (used > maxTokens || ++count > MaxNodes)
                {
                    Cut = true;
                    break;
                }

                node.Shown = true;
                if (node.Member is null) continue;
                Follow(node);
                open.AddRange(node.Children.Where(c => !c.Shown && !open.Contains(c)));
            }

            _roots.RemoveAll(r => !r.Shown);
        }

        void Follow(Node node)
        {
            var plain = new List<string>();
            double plainCost = node.Cost + CallCost;
            if (node.Depth >= MaxDepth) return;
            var told = new HashSet<string>(StringComparer.Ordinal);
            var steps = _graph.StepsOf(node.Member!);

            // A screen connects dozens of methods to one event of its signals: following each would leave no room for anything else.
            var together = steps.Where(s => s.Hands).GroupBy(s => s.How!).ToDictionary(g => g.Key, g => g.SelectMany(s => s.To).Distinct().ToList());
            foreach (var step in steps)
            {
                if (step.Hands && together[step.How!] is { Count: > MaxTogether } many)
                {
                    if (!told.Add(step.How!)) continue;
                    Flush();
                    foreach (var target in many.Where(_seen.Add)) _order.Add((target, plainCost));
                    node.Children.Add(new Node($"{many.Count} methods {step.How}: {string.Join(", ", many.Take(MaxNamed).Select(Named))}{(many.Count > MaxNamed ? $" and {many.Count - MaxNamed} more" : "")}", plainCost, null));
                    continue;
                }

                var targets = step.To.Where(t => told.Add((step.Event ?? "") + "/" + t)).ToList();
                foreach (var target in targets)
                {
                    bool usual = _graph.IsUsual(target, _cancellationToken), first = !_seen.Contains(target);
                    if (step.Event is { } name)
                    {
                        Flush();
                        _seen.Add(target);
                        var where = step.At is { } at && at.In != target && at.In != node.Member ? $", connected in {at.In?.ToString() ?? "code"} ({At(at.File, at.Line)})" : "";
                        Add($"sends {name} -> {Named(target)}{States(target)}{where}{(first ? "" : " (told elsewhere in this list)")}", EventCost, first ? target : null, 0);
                        if (first) _order.Add((target, node.Cost + EventCost));
                        continue;
                    }

                    // What every class uses is told once, next to the request, and not followed.
                    if (usual && step.How is null && node.Cost > 0) continue;
                    bool leads = first && !usual && (step.How is not null || step.To.Count > 1 || _graph.StepsOf(target).Count > 0) && node.Calls < MaxCalls && targets.IndexOf(target) <= MaxBehind;
                    double cost = target.Type == node.Member!.Type ? OwnCost : CallCost;
                    if (first) _order.Add((target, node.Cost + cost + (usual ? 100 : 0)));
                    _seen.Add(target);
                    if (!leads)
                    {
                        plain.Add(Named(target) + States(target) + (step.How is null ? "" : $" ({step.How})"));
                        continue;
                    }

                    Flush();
                    Add(How(step, target) + Named(target) + States(target) + (step.How is null ? "" : $" ({step.How})"), cost, target, node.Calls + 1);
                }
            }

            Flush();

            void Add(string text, double cost, CallGraph.Member? member, int calls) => node.Children.Add(new Node(text, node.Cost + cost, member) { Calls = calls, Depth = node.Depth + 1 });

            void Flush()
            {
                if (plain.Count > 0) node.Children.Add(new Node("calls " + string.Join(", ", plain), plainCost, null));
                plain.Clear();
            }
        }

        /// <summary>"calls ", or for a class behind an interface whether it is the one that is registered.</summary>
        string How(CallGraph.Step step, CallGraph.Member target)
        {
            if (step.Hands) return step.How!.StartsWith("handed", StringComparison.Ordinal) ? "hands on " : "connects ";
            if (step.How is not null || step.To.Count == 1 || target == step.To[0]) return "calls ";
            return _graph.Registered(step.To[0].Type, target.Type) is { } place ? $"which is, as registered at {At(place.File, place.Line)}, " : "which can be ";
        }

        IEnumerable<string> Callers(CallGraph.Member member, IReadOnlyList<CallGraph.Member> starts)
        {
            var places = _graph.CallersOf(member, _cancellationToken).GroupBy(p => (p.File, p.In)).Select(g => g.First()).ToList();
            foreach (var place in places.Take(2)) if (place.In is { } caller && !starts.Contains(caller)) _order.Add((caller, 1.5));
            if (places.Count > 0)
            {
                yield return "called by " + string.Join(", ", places.Take(MaxCallers).Select(p => $"{p.In?.ToString() ?? "code outside of a member"} ({At(p.File, p.Line)}){(p.How is null ? "" : " " + p.How)}")) +
                    (places.Count > MaxCallers ? $" and {places.Count - MaxCallers} more" : "");
            }

            if (_inXaml(member) is { } view) yield return "called by " + view;
        }

        string States(CallGraph.Member member)
        {
            var states = _graph.StatesOf(member).ToList();
            return states.Count == 0 ? "" : $" [sets {string.Join(", ", states.Take(4))}{(states.Count > 4 ? ", ..." : "")}]";
        }

        string Named(CallGraph.Member member) => $"{member} ({At(member.File, member.Line)})";

        // A place is written when the list is: the whole path once, then the name of the file.
        static readonly Regex Place = new("\u0001([^\u0002]*)\u0002", RegexOptions.CultureInvariant);

        string At(string file, int line) => $"\u0001{_display(file)}:{line}\u0002";

        public string Render()
        {
            var sb = new StringBuilder();
            var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in _roots) Write(root, 0);
            if (Cut) sb.Append("- ... and more; find_references and read show the rest\n");
            return sb.ToString().TrimEnd();

            void Write(Node node, int depth)
            {
                if (!node.Shown) return;
                sb.Append(depth == 0 ? "- " : new string(' ', depth * 2 + 2)).Append(Place.Replace(node.Text, m => Short(m.Groups[1].Value))).Append('\n');
                foreach (var child in node.Children) Write(child, depth + 1);
            }

            string Short(string place)
            {
                int colon = place.LastIndexOf(':');
                var path = place.Substring(0, colon);
                var name = path.Substring(path.LastIndexOf('/') + 1);
                if (known.TryGetValue(name, out var before)) return before.Equals(path, StringComparison.OrdinalIgnoreCase) ? name + place.Substring(colon) : place;
                known[name] = path;
                return place;
            }
        }
    }
}
