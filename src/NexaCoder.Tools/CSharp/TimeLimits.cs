using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// For a question about what happens when no answer comes: the timers and waits with a limit that the code it names leads to, how long
    /// they are, and what runs when they are over. That code is not in the calls: a timer is started ten calls away, and the method
    /// that gives up is only handed to it. A model that was asked what happens when the device does not answer told of a lost
    /// connection, and nothing of the 40 seconds after which the command is refused.
    /// </summary>
    internal sealed class TimeLimits
    {
        const int MaxCalls = 14;
        const int MaxSeen = 6000;
        const int MaxDone = 5;
        const int Near = 8; // lines around a timer in which a word of the question says that it is the one

        internal sealed class Limit
        {
            public Limit(CallGraph.Member member, string file, int line, string text, CallGraph.Member? then)
            {
                In = member;
                File = file;
                Line = line;
                Text = text;
                Then = then;
            }

            public CallGraph.Member In { get; }
            public string File { get; }
            public int Line { get; }
            public string Text { get; }

            /// <summary>What runs when the time is over.</summary>
            public CallGraph.Member? Then { get; }

            /// <summary>It comes again and again, so it is no limit for one answer.</summary>
            public bool Repeats { get; set; }

            /// <summary>The calls that lead there from what the question names; empty when none were found.</summary>
            public List<CallGraph.Member> Way { get; set; } = new();
            public int Words { get; set; }

            /// <summary>The timer is kept under a word of the question: AddTimer(Commands.START, timer).</summary>
            public bool IsNamed { get; set; }
            public int More { get; set; }
        }

        static readonly Regex May = new(@"Timer\s*[({]|WaitOne\s*\(|\.Wait\s*\(|CancelAfter\s*\(|SpinUntil\s*\(|Timeout\s*=", RegexOptions.CultureInvariant);
        static readonly Regex Asks = new(@"^(?:Get|Find|Is|Has|To|Try|Exists|Contains)(?![a-z])", RegexOptions.CultureInvariant);
        static readonly Regex Logs = new(@"^(?:Log|Logger|Logging|LogManager|Trace|Tracer|Debug)$", RegexOptions.CultureInvariant);

        readonly CallGraph _graph;
        readonly SymbolIndex _index;
        readonly Func<string, string> _read;
        readonly Dictionary<string, SyntaxNode> _roots = new(StringComparer.Ordinal);
        ILookup<string, (string File, SymbolIndex.Entry Entry)>? _fields;

        public TimeLimits(CallGraph graph, SymbolIndex index, Func<string, string> read)
        {
            _graph = graph;
            _index = index;
            _read = read;
        }

        /// <summary>The limits that the starts lead to, those that a word of the question stands at first.</summary>
        /// <param name="words">What the question says in the letters of code: "START".</param>
        public List<Limit> Find(IReadOnlyList<CallGraph.Member> starts, IReadOnlyCollection<string> words, int max, CancellationToken cancellationToken)
        {
            var before = Reached(starts, cancellationToken);
            var said = words.Where(w => w.Length > 1).Select(w => new Regex(@"(?<![A-Za-z0-9])" + Regex.Escape(w) + @"(?![A-Za-z0-9])", RegexOptions.CultureInvariant)).ToList();
            var found = new List<Limit>();
            foreach (var file in _graph.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = _read(file);
                if (!May.IsMatch(text)) continue;
                string[]? lines = null;
                foreach (var node in Root(file).DescendantNodes())
                {
                    if (node is not (ObjectCreationExpressionSyntax or InvocationExpressionSyntax or AssignmentExpressionSyntax) || _graph.Around(file, LineOf(node)) is not { } member || Of(node, file, member) is not { } limit) continue;
                    lines ??= text.Split('\n');
                    var around = lines.Skip(Math.Max(0, limit.Line - 1 - Near)).Take(2 * Near + 1).ToList();
                    limit.Words = said.Count(w => around.Any(w.IsMatch) || w.IsMatch(member.Name));
                    limit.IsNamed = said.Any(w => around.Any(l => l.Contains("Timer") && w.IsMatch(l)));
                    if (before.ContainsKey(member)) for (CallGraph.Member? at = member; at is not null; at = before[at]) limit.Way.Insert(0, at);
                    if (limit.Way.Count > 0 || limit.Words > 0) found.Add(limit);
                }
            }

            // The same method at the end of several timers is told once.
            return found.OrderBy(l => l.Way.Count == 0).ThenBy(l => l.Repeats).ThenBy(l => !l.IsNamed).ThenBy(l => l.Words == 0).ThenBy(l => l.Then is null).ThenBy(l => l.Way.Count)
                .ThenByDescending(l => _graph.Derived(l.In.Type).Count).ThenByDescending(l => l.Words)
                .GroupBy(l => l.Then is { } then ? then + l.Text : l.In + l.Text).Select(g => { var first = g.First(); first.More = g.Count() - 1; return first; }).Take(max).ToList();
        }

        public string Render(IReadOnlyList<Limit> limits, Func<string, string> display)
        {
            var told = new HashSet<CallGraph.Member>();
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return string.Concat(limits.Select(l => $"- a time limit{(l.Way.Count > 1 ? " on the way " + string.Join(" -> ", l.Way.Select(Told)) : " in " + Told(l.In))}: line {l.Line} {l.Text}" +
                $"{(l.Then is { } then ? $"; when that time is over, {Told(then)} runs{Does(then)}" : "")}{(l.More > 0 ? $" (the same in {l.More} more {(l.More == 1 ? "place" : "places")})" : "")}\n"));

            string Told(CallGraph.Member member)
            {
                if (!told.Add(member)) return member.ToString();
                var (file, entry) = member.Parts[0];
                return $"{member} ({(files.Add(file) ? display(file) : Path.GetFileName(file))}:{entry.Line})";
            }
        }

        /// <summary>What it does, without what it only looks up.</summary>
        string Does(CallGraph.Member member)
        {
            var calls = _graph.StepsOf(member).SelectMany(s => _graph.BaseFirst(s.To).Take(1))
                .Where(t => t != member && !_graph.IsSingleton(t) && t.Parts[0].Entry.Kind == "method" && !Logs.IsMatch(t.Type) && !Asks.IsMatch(t.Name)).Distinct().ToList();
            return calls.Count == 0 ? "" : ", which calls " + string.Join(", ", calls.Take(MaxDone)) + (calls.Count > MaxDone ? " and more" : "");
        }

        /// <summary>Everything the starts lead to, each with the member before it on the shortest way.</summary>
        Dictionary<CallGraph.Member, CallGraph.Member?> Reached(IReadOnlyList<CallGraph.Member> starts, CancellationToken cancellationToken)
        {
            var before = new Dictionary<CallGraph.Member, CallGraph.Member?>();
            var now = new List<CallGraph.Member>();
            foreach (var start in starts)
            {
                if (before.ContainsKey(start)) continue;
                before[start] = null;
                now.Add(start);
            }

            for (int i = 0; i < MaxCalls && now.Count > 0 && before.Count < MaxSeen; i++)
            {
                var next = new List<CallGraph.Member>();
                foreach (var member in now)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var target in _graph.StepsOf(member).SelectMany(s => _graph.BaseFirst(s.To)))
                    {
                        if (before.ContainsKey(target) || _graph.IsSingleton(target) || Logs.IsMatch(target.Type)) continue;
                        before[target] = member;
                        next.Add(target);
                    }
                }

                now = next;
            }

            return before;
        }

        Limit? Of(SyntaxNode node, string file, CallGraph.Member member)
        {
            switch (node)
            {
                case ObjectCreationExpressionSyntax made when Last(made.Type.ToString()) == "Timer":
                    return OfTimer(made, file, member);
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax on } call when call.ArgumentList.Arguments is { Count: > 0 } arguments &&
                    on.Name.Identifier.ValueText is "WaitOne" or "Wait" or "CancelAfter" or "SpinUntil":
                    var last = on.Name.Identifier.ValueText is "SpinUntil" ? arguments[arguments.Count - 1].Expression : arguments[0].Expression;
                    if (Value(last, file, member.Type) is not { } wait || wait <= 0) return null; // a token, or without an end
                    return new Limit(member, file, LineOf(call), on.Name.Identifier.ValueText == "CancelAfter" ? $"cancels after {Say(wait, last)} ({Short(call)})" : $"waits at most {Say(wait, last)} ({Short(call)})", null);
                case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax property } set when set.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                    property.Name.Identifier.ValueText.EndsWith("Timeout", StringComparison.Ordinal) && Value(set.Right, file, member.Type) is { } value && value > 0:
                    return new Limit(member, file, LineOf(set), $"sets {Short(set)}", null);
                default:
                    return null;
            }
        }

        Limit? OfTimer(ObjectCreationExpressionSyntax made, string file, CallGraph.Member member)
        {
            var arguments = made.ArgumentList?.Arguments.Select(a => a.Expression).ToList() ?? new List<ExpressionSyntax>();
            var kept = made.Ancestors().TakeWhile(a => a is not StatementSyntax).Select(a => a switch
            {
                AssignmentExpressionSyntax set => set.Left.ToString(),
                VariableDeclaratorSyntax variable => variable.Identifier.ValueText,
                _ => null,
            }).FirstOrDefault(n => n is not null);
            var body = made.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();

            var then = arguments.Count > 0 ? Handed(arguments[0], file) : null;
            if (then is not null)
            {
                var due = arguments.Count > 2 ? arguments[2] : null;
                var again = arguments.Count > 3 ? arguments[3] : null;
                if ((due is null || Value(due, file, member.Type) is <= 0) && kept is not null)
                {
                    // Made first and started with Change(40 * 1000, 0).
                    var change = body?.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(c => c.Expression is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Change" } } } m &&
                        m.Expression.ToString() == kept && c.SpanStart > made.SpanStart && c.ArgumentList.Arguments.Count == 2);
                    due = change?.ArgumentList.Arguments[0].Expression;
                    again = change?.ArgumentList.Arguments[1].Expression;
                }

                if (due is null) return new Limit(member, file, LineOf(made), "makes a timer that is started elsewhere", then);
                bool repeats = again is not null && Value(again, file, member.Type) is > 0;
                return new Limit(member, file, LineOf(made), $"starts a timer of {Say(Value(due, file, member.Type), due)}{(repeats ? $", then every {Say(Value(again!, file, member.Type), again!)}" : "")}", then) { Repeats = repeats };
            }

            // System.Timers.Timer and the timers of a window: the time is a property, the method an event.
            var sets = body?.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => a.Left is MemberAccessExpressionSyntax m && (m.Expression.ToString() == kept || m.Expression.Span.Contains(made.Span))).ToList() ?? new List<AssignmentExpressionSyntax>();
            var handler = sets.FirstOrDefault(a => a.IsKind(SyntaxKind.AddAssignmentExpression) && ((MemberAccessExpressionSyntax)a.Left).Name.Identifier.ValueText is "Elapsed" or "Tick")?.Right;
            if (handler is null || Handed(handler, file) is not { } tells) return null;
            var time = sets.FirstOrDefault(a => ((MemberAccessExpressionSyntax)a.Left).Name.Identifier.ValueText == "Interval")?.Right ??
                made.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().FirstOrDefault(a => a.Left.ToString() == "Interval")?.Right ?? arguments.FirstOrDefault(a => Value(a, file, member.Type) is > 0);
            if (time is null) return null;
            bool once = body!.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.Left.ToString().EndsWith("AutoReset", StringComparison.Ordinal) && a.Right.IsKind(SyntaxKind.FalseLiteralExpression));
            return new Limit(member, file, LineOf(made), $"starts a timer of {Say(Value(time, file, member.Type), time)}{(once ? "" : " that comes again and again")}", tells) { Repeats = !once };
        }

        /// <summary>The method that is handed over: "GiveUp", "this.GiveUp", "new ElapsedEventHandler(GiveUp)", "_ => GiveUp()".</summary>
        CallGraph.Member? Handed(ExpressionSyntax given, string file)
        {
            var name = given switch
            {
                IdentifierNameSyntax n => n.Identifier.ValueText,
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                ObjectCreationExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } one } } => one[0].Expression is IdentifierNameSyntax or MemberAccessExpressionSyntax ? Last(one[0].Expression.ToString()) : null,
                AnonymousFunctionExpressionSyntax f => f.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(i => i.Expression is MemberAccessExpressionSyntax m ? m.Name.Identifier.ValueText : (i.Expression as IdentifierNameSyntax)?.Identifier.ValueText)
                    .FirstOrDefault(n => n is not null && _graph.Named(n).Any()),
                _ => null,
            };
            if (name is null) return null;
            return _graph.In(file, name) is { Parts: { Count: > 0 } } own && own.Parts[0].Entry.Kind == "method" ? own : _graph.Named(name).FirstOrDefault(m => m.Parts[0].Entry.Kind == "method" && _graph.HasBody(m));
        }

        /// <summary>A time in milliseconds, from numbers, constants and variables that are set once; null when it is only known when the program runs.</summary>
        double? Value(ExpressionSyntax expression, string file, string type, int depth = 0)
        {
            if (depth > 6) return null;
            double? Of(ExpressionSyntax part) => Value(part, file, type, depth + 1);
            switch (expression)
            {
                case LiteralExpressionSyntax { Token: { Value: IConvertible number and not (string or bool or char) } }:
                    return number.ToDouble(CultureInfo.InvariantCulture);
                case ParenthesizedExpressionSyntax inner:
                    return Of(inner.Expression);
                case CastExpressionSyntax cast:
                    return Of(cast.Expression);
                case PrefixUnaryExpressionSyntax minus when minus.IsKind(SyntaxKind.UnaryMinusExpression):
                    return -Of(minus.Operand);
                case BinaryExpressionSyntax two:
                    return two.Kind() switch
                    {
                        SyntaxKind.MultiplyExpression => Of(two.Left) * Of(two.Right),
                        SyntaxKind.AddExpression => Of(two.Left) + Of(two.Right),
                        SyntaxKind.SubtractExpression => Of(two.Left) - Of(two.Right),
                        _ => null,
                    };
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax span, ArgumentList: { Arguments: { Count: 1 } one } } when Last(span.Expression.ToString()) == "TimeSpan":
                    return Of(one[0].Expression) * span.Name.Identifier.ValueText switch { "FromMilliseconds" => 1, "FromSeconds" => 1000, "FromMinutes" => 60_000, "FromHours" => 3_600_000, _ => null };
                case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                    return Named(expression, file, type, depth);
                default:
                    return null;
            }
        }

        double? Named(ExpressionSyntax expression, string file, string type, int depth)
        {
            var text = expression.ToString();
            var name = Last(text);
            if (expression is IdentifierNameSyntax)
            {
                var body = expression.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
                if (body is BaseMethodDeclarationSyntax { ParameterList: { } parameters } && parameters.Parameters.Any(p => p.Identifier.ValueText == name)) return null;
                var values = body?.DescendantNodes().Where(n => n.SpanStart < expression.SpanStart).Select(n => n switch
                {
                    VariableDeclaratorSyntax v when v.Identifier.ValueText == name => v.Initializer?.Value,
                    AssignmentExpressionSyntax a when a.Left.ToString() == name => a.Right,
                    _ => null,
                }).Where(v => v is not null && v != expression && !v.Span.Contains(expression.Span)).Select(v => Value(v!, file, type, depth + 1)).Distinct().ToList();
                if (values?.Count > 0) return values.Count == 1 ? values[0] : null;
            }

            _fields ??= _graph.Sources.SelectMany(f => _index.Entries(f).Where(e => e.Kind is "field" or "const").Select(e => (File: f, Entry: e))).ToLookup(e => e.Entry.Name, StringComparer.Ordinal);
            var owner = expression is MemberAccessExpressionSyntax { Expression: not ThisExpressionSyntax } of ? Last(of.Expression.ToString()) : type;
            var known = _fields[name].Where(f => Last(f.Entry.Container) == owner).Select(f => (f.File, Value: Root(f.File).DescendantNodes().OfType<VariableDeclaratorSyntax>()
                .FirstOrDefault(v => v.Identifier.ValueText == name && LineOf(v) >= f.Entry.Line && LineOf(v) <= f.Entry.EndLine))).ToList();
            var fixedOnes = known.Where(k => k.Value?.Initializer is not null && k.Value.Parent?.Parent is FieldDeclarationSyntax field && field.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword) || m.IsKind(SyntaxKind.ReadOnlyKeyword)))
                .Select(k => Value(k.Value!.Initializer!.Value, k.File, owner, depth + 1)).Distinct().ToList();
            return fixedOnes.Count == 1 ? fixedOnes[0] : null;
        }

        static string Say(double? value, ExpressionSyntax from)
        {
            var text = Short(from);
            if (value is not { } ms) return $"`{text}`" + (text.Contains("TimeSpan") ? "" : " ms");
            var said = ms >= 120_000 && ms % 60_000 == 0 ? $"{ms / 60_000:0} min" : ms >= 1000 ? (ms / 1000).ToString("0.###", CultureInfo.InvariantCulture) + " s" : ms.ToString("0", CultureInfo.InvariantCulture) + " ms";
            return from is IdentifierNameSyntax or MemberAccessExpressionSyntax ? $"{said} ({text})" : said;
        }

        SyntaxNode Root(string file) => _roots.TryGetValue(file, out var root) ? root : _roots[file] = CSharpStructure.Parse(_read(file)).GetRoot();

        static string Last(string name) => name.Substring(name.LastIndexOf('.') + 1);

        static string Short(SyntaxNode node)
        {
            var text = Regex.Replace(node.ToString(), @"\s+", " ");
            return text.Length <= 70 ? text : text.Substring(0, 67) + "...";
        }

        static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
