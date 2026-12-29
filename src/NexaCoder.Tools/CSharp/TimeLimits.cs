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
    /// The other half is what ends the wait before: the code that takes the answer stops the timer that was kept under the same name, or
    /// sets the event that is waited for. No call leads there from the code that asked.
    /// </summary>
    internal sealed class TimeLimits
    {
        const int MaxCalls = 14;
        const int MaxSeen = 6000;
        const int MaxDone = 5;
        const int MaxEnds = 3;
        const int NearCalls = 4;
        const int MaxBack = 3; // further back is what asked for something else too
        const int MaxSending = 7; // calls from the wait to where the request goes out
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

            /// <summary>What is thrown when the time is over, where nothing is called: "SecsTimeoutException".</summary>
            public string? Throws { get; set; }

            /// <summary>It comes again and again, so it is no limit for one answer.</summary>
            public bool Repeats { get; set; }

            /// <summary>The calls that lead there from what the question names; empty when none were found.</summary>
            public List<CallGraph.Member> Way { get; set; } = new();
            public int Words { get; set; }

            /// <summary>What the timer is kept under ("Commands.START"), or the field that holds the timer or the event ("._done").</summary>
            public string? Key { get; set; }

            /// <summary>What ends the wait before its time is over: the code that takes the answer, that of base classes first.</summary>
            public List<(CallGraph.Member In, int Line)> Ends { get; set; } = new();

            /// <summary>The calls from there to where the request goes out.</summary>
            public List<CallGraph.Member> Sends { get; set; } = new();

            /// <summary>The timer is kept under a word of the question: AddTimer(Commands.START, timer).</summary>
            public bool IsNamed { get; set; }
            public int More { get; set; }
        }

        static readonly Regex May = new(@"Timer\s*[({]|WaitOne\s*\(|\.Wait\s*\(|CancelAfter\s*\(|SpinUntil\s*\(|Timeout\s*=|WhenAny\s*\(|WaitAsync\s*\(|\bDelay(?:Async)?\s*\(|CancellationTokenSource\s*\(\s*[^)\s]", RegexOptions.CultureInvariant);
        static readonly Regex Stopping = new(@"^(?:Try)?(?:Delete|Remove|Stop|Cancel|Kill|Clear)", RegexOptions.CultureInvariant);
        static readonly HashSet<string> Stops = new(StringComparer.Ordinal) { "Dispose", "Stop", "Set", "SetResult", "TrySetResult", "Release", "Signal" };
        static readonly Regex GoesOut = new(@"^(?!On[A-Z]|Is[A-Z]|Can[A-Z]).*(?<![a-z])(?:Write|Send|Transmit)(?![a-z])", RegexOptions.CultureInvariant);
        static readonly Regex Closing = new(@"^(?:Dispose|Close|Stop|Shutdown|Finali[sz]e|OnClos|OnExit)", RegexOptions.CultureInvariant); // ends everything, not this wait
        static readonly Regex Times = new(@"(?:[Tt]ime(?:[Oo]ut|Span)?|TIMEOUT|[Dd]eadline|[Dd]elay|[Ll]imit|[Bb]ound|[Bb]udget|[Pp]eriod|[Ii]nterval)(?:Ms|Millis\w*|Sec\w*)?$|^_?[Tt]\d$|TimeSpan\.From", RegexOptions.CultureInvariant);
        static readonly Regex Asks = new(@"^(?:Get|Find|Is|Has|To|Try|Exists|Contains)(?![a-z])", RegexOptions.CultureInvariant);
        static readonly Regex Logs = new(@"^(?:Log|Logger|Logging|LogManager|Trace|Tracer|Debug)$", RegexOptions.CultureInvariant);

        readonly CallGraph _graph;
        readonly SymbolIndex _index;
        readonly Func<string, string> _read;
        readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);
        readonly Dictionary<string, SyntaxNode> _roots = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<InvocationExpressionSyntax>> _ending = new(StringComparer.Ordinal); // the calls that can end a wait, by file
        readonly Dictionary<string, IReadOnlyList<(string Name, string Type)>> _held = new(StringComparer.Ordinal);
        ILookup<string, (string File, SymbolIndex.Entry Entry)>? _fields;

        public TimeLimits(CallGraph graph, SymbolIndex index, Func<string, string> read)
        {
            _graph = graph;
            _index = index;
            _read = f => _texts.TryGetValue(f, out var text) ? text : _texts[f] = read(f);
        }

        /// <summary>The limits that the starts lead to, those that a word of the question stands at first.</summary>
        /// <param name="words">What the question says in the letters of code: "START".</param>
        /// <param name="onlyEnded">Only those near the starts that other code ends.</param>
        public List<Limit> Find(IReadOnlyList<CallGraph.Member> starts, IReadOnlyCollection<string> words, int max, CancellationToken cancellationToken, bool onlyEnded = false)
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
            if (onlyEnded) found.RemoveAll(l => l.Way.Count == 0 || l.Repeats || l.Key is null || (l.Words == 0 && l.Way.Count > NearCalls));
            var chosen = found.OrderBy(l => l.Way.Count == 0).ThenBy(l => l.Repeats).ThenBy(l => !l.IsNamed).ThenBy(l => l.Words == 0).ThenBy(l => l.Then is null).ThenBy(l => l.Way.Count)
                .ThenByDescending(l => _graph.Derived(l.In.Type).Count).ThenByDescending(l => l.Words)
                .GroupBy(l => l.Then is { } then ? then + l.Text : l.In + l.Text).Select(g => { var first = g.First(); first.More = g.Count() - 1; return first; }).Take(onlyEnded ? max * 4 : max).ToList();
            foreach (var limit in chosen.Where(l => l.Key is not null))
            {
                limit.Ends = EndsOf(limit, cancellationToken);
                // "Send" registers the wait first and sends then: the request goes out from a method before the wait.
                if (limit.Ends.Count > 0) limit.Sends = Enumerable.Reverse(limit.Way).Take(MaxBack).DefaultIfEmpty(limit.In).Select(m => SendingFrom(m, limit, said, cancellationToken)).FirstOrDefault(s => s.Count > 0) ?? limit.Sends;
            }

            return onlyEnded ? chosen.Where(l => l.Ends.Count > 0).Take(max).ToList() : chosen;
        }

        /// <summary>The code elsewhere that stops the timer or sets the event of a limit.</summary>
        List<(CallGraph.Member In, int Line)> EndsOf(Limit limit, CancellationToken cancellationToken)
        {
            var ends = new List<(CallGraph.Member In, int Line)>();
            var word = Regex.Match(limit.Key!, @"\w+(?=\W*$)", RegexOptions.CultureInvariant).Value;
            bool own = limit.Key![0] == '.'; // a field: only its own class can reach it
            foreach (var file in own ? limit.In.Parts.Select(p => p.File).Concat(_graph.Types(limit.In.Type).Select(t => t.File)).Distinct() : _graph.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_read(file).Contains(word)) continue;
                foreach (var call in Ending(file))
                {
                    var name = NameOf(call)!;
                    if (own ? !Stops.Contains(name) || (On(call) != limit.Key.Substring(1) && !IsFrom(call, limit.Key.Substring(1))) : !Stopping.IsMatch(name) || !call.ArgumentList.Arguments.Any(a => KeyOf(a.Expression) == limit.Key)) continue;
                    if (_graph.Around(file, LineOf(call)) is not { } member) continue;
                    if (own && name == "Release" && member == limit.In) return new List<(CallGraph.Member In, int Line)>(); // a lock: nobody else gives an answer
                    if (member != limit.In && member != limit.Then && !Closing.IsMatch(member.Name) && (limit.Then is null || !member.Name.Contains(limit.Then.Name)) && !ends.Any(e => e.In == member)) ends.Add((member, LineOf(call)));
                }
            }

            // Best what answers as the end of the time does ("Reply(NACK)", "Reply(ACK)"); then one of each kind: "PLC_...", "OPC_...".
            var answers = new HashSet<CallGraph.Member>(limit.Then is { } then ? Doing(then).Where(m => !ends.Any(e => e.In == m) && !Stopping.IsMatch(m.Name)) : Enumerable.Empty<CallGraph.Member>());
            return ends.Select(e => (End: e, Same: Doing(e.In).Count(answers.Contains))).OrderByDescending(e => e.Same > 0).ThenByDescending(e => _graph.Derived(e.End.In.Type).Count).ThenByDescending(e => e.Same)
                .GroupBy(e => Regex.Match(e.End.In.Name, "^[A-Z]*[a-z0-9]*", RegexOptions.CultureInvariant).Value).SelectMany(g => g.Select((e, i) => (e.End, Number: i))).OrderBy(e => e.Number).Select(e => e.End).ToList();
        }

        List<InvocationExpressionSyntax> Ending(string file) => _ending.TryGetValue(file, out var known) ? known : _ending[file] = Root(file).DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(c => NameOf(c) is { } name && (Stops.Contains(name) || Stopping.IsMatch(name))).ToList();

        /// <summary>The shortest calls from where the wait begins to where something is written or sent.</summary>
        List<CallGraph.Member> SendingFrom(CallGraph.Member start, Limit limit, List<Regex> said, CancellationToken cancellationToken)
        {
            // What the ends of the wait do too is the reply to who asked, not the request.
            var refuses = new HashSet<string>(new[] { limit.Then, limit.Ends[0].In }.OfType<CallGraph.Member>().SelectMany(m => Doing(m).Append(m)).Select(m => m.Name), StringComparer.Ordinal);
            var before = new Dictionary<CallGraph.Member, CallGraph.Member?> { [start] = null };
            var now = new List<CallGraph.Member> { start };
            for (int i = 0; i < MaxSending && now.Count > 0 && before.Count < MaxSeen; i++)
            {
                var next = new List<CallGraph.Member>();
                foreach (var member in now)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Of what several classes override, what holds for most of them.
                    var targets = _graph.StepsOf(member).SelectMany(s => _graph.BaseFirst(s.To).GroupBy(t => t.Name).Select(g => g.First())).ToList();
                    if (targets.Any(IsAsked)) targets.RemoveAll(t => !IsAsked(t)); // of PLC_START and PLC_CANCEL the one of the question
                    foreach (var target in targets)
                    {
                        if (before.ContainsKey(target) || refuses.Contains(target.Name) || _graph.IsSingleton(target) || Logs.IsMatch(target.Type)) continue;
                        before[target] = member;
                        next.Add(target);
                        if (!GoesOut.IsMatch(target.Name)) continue;
                        var way = new List<CallGraph.Member>();
                        for (CallGraph.Member? at = target; at is not null; at = before[at]) way.Insert(0, at);
                        return way;
                    }
                }

                now = next;
            }

            return new List<CallGraph.Member>();

            bool IsAsked(CallGraph.Member member) => said.Any(w => w.IsMatch(member.Name));
        }

        public string Render(IReadOnlyList<Limit> limits, Func<string, string> display)
        {
            var told = new HashSet<CallGraph.Member>();
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return string.Concat(limits.Select(l => $"- a time limit{(l.Way.Count > 1 ? " on the way " + string.Join(" -> ", l.Way.Select(Told)) : " in " + Told(l.In))}: line {l.Line} {l.Text}" +
                $"{(l.Then is { } then ? $"; when that time is over, {Told(then)} runs{Does(then)}" : l.Throws is { } thrown ? $"; when that time is over, it throws {thrown}" : "")}{(l.More > 0 ? $" (the same in {l.More} more {(l.More == 1 ? "place" : "places")})" : "")}\n" + Ended(l)));

            // The question goes on there when the answer comes.
            string Ended(Limit l)
            {
                if (l.Ends.Count == 0) return "";
                var first = l.Ends[0].In;
                var caller = _graph.CallersOf(first, CancellationToken.None).Select(p => p.In).FirstOrDefault(m => m is not null && m != first);
                var others = l.Ends.Skip(1).Select(e => e.In).GroupBy(m => m.Name).Select(g => g.First()).Take(MaxEnds - 1).ToList();
                int more = l.Ends.Count - 1 - others.Count;
                return (l.Sends.Count > 1 ? $"  the request goes out by {string.Join(" -> ", l.Sends.Select(Told))}\n" : "") +
                    $"  when the answer comes in time, {Told(first)}{(caller is null ? "" : $", called by {Told(caller)},")} ends that wait{Does(first).Replace(", which calls", " and calls")}" +
                    $"{(others.Count > 0 ? "; so do " + string.Join(", ", others.Select(Told)) : "")}{(more > 0 ? $" and {more} more" : "")}\n";
            }

            string Told(CallGraph.Member member)
            {
                if (!told.Add(member)) return member.ToString();
                var (file, entry) = member.Parts[0];
                return $"{member} ({(files.Add(file) ? display(file) : Path.GetFileName(file))}:{entry.Line})";
            }
        }

        /// <summary>What it does, without what it only looks up.</summary>
        IEnumerable<CallGraph.Member> Doing(CallGraph.Member member) => _graph.StepsOf(member).SelectMany(s => _graph.BaseFirst(s.To).Take(1))
            .Where(t => t != member && !_graph.IsSingleton(t) && t.Parts[0].Entry.Kind == "method" && !Logs.IsMatch(t.Type) && !Asks.IsMatch(t.Name)).Distinct();

        string Does(CallGraph.Member member)
        {
            var calls = Doing(member).ToList();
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
                    if (!IsTime(last, file, member.Type)) return null; // a token, or without an end
                    return new Limit(member, file, LineOf(call), $"{(on.Name.Identifier.ValueText == "CancelAfter" ? "cancels after" : "waits at most")} {Say(last, file, member.Type)} ({Short(call)})", null)
                        { Key = on.Name.Identifier.ValueText is "Wait" or "WaitOne" ? HolderOf(on.Expression, call, member.Type) : null, Throws = ThrownAfter(call) };
                // await pending.Task.WaitAsync(timeout)
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "WaitAsync" } } } of } call when call.ArgumentList.Arguments is { Count: > 0 } arguments && IsTime(arguments[0].Expression, file, member.Type):
                    return new Limit(member, file, LineOf(call), $"waits at most {Say(arguments[0].Expression, file, member.Type)} ({Short(call)})", null) { Key = HolderOf(of.Expression, call, member.Type), 
                        Throws = ThrownAfter(call) ?? (of.Expression is InvocationExpressionSyntax or MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Task" } } } ? "TimeoutException" : null) }; // a semaphore says false
                // await Task.WhenAny(pending.Task, Task.Delay(timeout))
                case InvocationExpressionSyntax call when NameOf(call) == "WhenAny" && call.ArgumentList.Arguments is { Count: > 1 } several:
                    var delay = several.Select(a => DelayIn(a.Expression)).FirstOrDefault(d => d is not null);
                    var other = several.Select(a => a.Expression).FirstOrDefault(a => DelayIn(a) is null);
                    if (delay is null || other is null || !IsTime(delay, file, member.Type)) return null;
                    return new Limit(member, file, LineOf(call), $"waits at most {Say(delay, file, member.Type)} for {Short(other)}", null) { Key = HolderOf(other, call, member.Type), Throws = ThrownAfter(call) };
                // await Task.Delay(timeout); pending.TrySetException(new TimeoutException());
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Delay" or "DelayAsync" } } } } call when call.ArgumentList.Arguments is { Count: > 0 } arguments && GivenUpAfter(call) is { } gives &&
                    HolderOf(((MemberAccessExpressionSyntax)gives.Expression).Expression, call, member.Type) is { } holds:
                    return new Limit(member, file, LineOf(call), $"lets the wait fail after {Say(arguments[0].Expression, file, member.Type)} ({Short(gives.Expression)})", null)
                        { Key = holds, Throws = gives.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Select(o => Last(o.Type.ToString())).FirstOrDefault() };
                case ObjectCreationExpressionSyntax { ArgumentList: { Arguments: { Count: > 0 } given } } source when Last(source.Type.ToString()) == "CancellationTokenSource" && IsTime(given[0].Expression, file, member.Type):
                    return new Limit(member, file, LineOf(source), $"cancels after {Say(given[0].Expression, file, member.Type)} ({Short(source)})", null);
                case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax property } set when set.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                    property.Name.Identifier.ValueText.EndsWith("Timeout", StringComparison.Ordinal) && Value(set.Right, file, member.Type) is { } value && value > 0:
                    return new Limit(member, file, LineOf(set), $"sets {Short(set)}", null);
                default:
                    return null;
            }
        }

        /// <summary>A length of time, and not a token or a wait without an end.</summary>
        bool IsTime(ExpressionSyntax given, string file, string type) => Value(given, file, type) is { } known ? known > 0
            : !given.ToString().Contains("Infinite") && (Times.IsMatch(Last(given.ToString())) || Times.IsMatch(given.ToString()) || TypeOf(given, type) is "TimeSpan" or "TimeSpan?");

        /// <summary>The time in "Task.Delay(time)", also by a variable: var timer = _clock.Delay(time, token).</summary>
        static ExpressionSyntax? DelayIn(ExpressionSyntax given)
        {
            if (given is BinaryExpressionSyntax otherwise && otherwise.IsKind(SyntaxKind.CoalesceExpression)) return DelayIn(otherwise.Left);
            if (given is InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: > 0 } arguments } } call && NameOf(call) is "Delay" or "DelayAsync") return arguments[0].Expression;
            if (given is not IdentifierNameSyntax { Identifier: { ValueText: var name } }) return null;
            var set = SetTo(given) ?? BodyOf(given)?.DescendantNodes().OfType<AssignmentExpressionSyntax>().FirstOrDefault(a => a.Left.ToString() == name)?.Right;
            return set is not null ? set is IdentifierNameSyntax ? null : DelayIn(set) : Regex.IsMatch(name, "^(?:timeout|timer|deadline|delay)", RegexOptions.CultureInvariant) ? given : null; // a task that was given
        }

        /// <summary>What a variable of the method is declared with.</summary>
        static ExpressionSyntax? SetTo(ExpressionSyntax variable) => BodyOf(variable)?.DescendantNodes().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Identifier.ValueText == variable.ToString())?.Initializer?.Value;

        static MemberDeclarationSyntax? BodyOf(SyntaxNode node) => node.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();

        /// <summary>"pending.TrySetException(...)" after a delay in the same method.</summary>
        static InvocationExpressionSyntax? GivenUpAfter(InvocationExpressionSyntax delay) => BodyOf(delay)?.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .FirstOrDefault(c => c.SpanStart > delay.SpanStart && LoopOf(c) == LoopOf(delay) && c.Expression is MemberAccessExpressionSyntax && NameOf(c) is "TrySetException" or "SetException" or "TrySetCanceled" or "SetCanceled");

        static SyntaxNode? LoopOf(SyntaxNode node) => node.Ancestors().FirstOrDefault(a => a is WhileStatementSyntax or ForStatementSyntax or DoStatementSyntax or CommonForEachStatementSyntax);

        /// <summary>The exception about the time that is thrown after a wait.</summary>
        static string? ThrownAfter(SyntaxNode wait) => BodyOf(wait)?.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Where(o => o.SpanStart > wait.SpanStart && o.Parent is ThrowStatementSyntax or ThrowExpressionSyntax).Select(o => Last(o.Type.ToString())).FirstOrDefault(t => t.Contains("Timeout"));

        /// <summary>The type a parameter, a variable or a field of the class is declared with; null for others.</summary>
        string? TypeOf(ExpressionSyntax given, string type)
        {
            if (given is not (IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax })) return null;
            var name = Last(given.ToString());
            var body = BodyOf(given);
            if (body is BaseMethodDeclarationSyntax method && method.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.ValueText == name) is { Type: { } declared }) return declared.ToString();
            if (body?.DescendantNodes().OfType<VariableDeclaratorSyntax>().FirstOrDefault(v => v.Identifier.ValueText == name) is { Parent: VariableDeclarationSyntax variable } one)
                return !variable.Type.IsVar ? variable.Type.ToString() : (one.Initializer?.Value as ObjectCreationExpressionSyntax)?.Type.ToString();
            return FieldsOf(type).FirstOrDefault(f => f.Name == name).Type;
        }

        /// <summary>The fields and properties of a class with their types.</summary>
        IReadOnlyList<(string Name, string Type)> FieldsOf(string type)
        {
            if (_held.TryGetValue(type, out var known)) return known;
            return _held[type] = _graph.Types(type).Select(t => t.File).Distinct().SelectMany(f => Root(f).DescendantNodes().OfType<TypeDeclarationSyntax>()).Where(t => t.Identifier.ValueText == type).SelectMany(t => t.Members)
                .SelectMany(m => m is FieldDeclarationSyntax field ? field.Declaration.Variables.Select(v => (v.Identifier.ValueText, field.Declaration.Type.ToString()))
                    : m is PropertyDeclarationSyntax property ? new[] { (property.Identifier.ValueText, property.Type.ToString()) } : Enumerable.Empty<(string, string)>()).ToList();
        }

        /// <summary>
        /// The field that holds what is waited for, as "._pending": the field itself, the one a variable is put into ("_pending[id] = source",
        /// "_pending.TryAdd(id, source)"), or the only one of the class that can hold a parameter of its type.
        /// </summary>
        string? HolderOf(ExpressionSyntax given, SyntaxNode from, string type)
        {
            // "source.Task", "request.Reply.Task.ConfigureAwait(false)": what it begins with.
            while (true)
            {
                if (given is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax called }) given = called.Expression;
                else if (given is MemberAccessExpressionSyntax { Expression: not ThisExpressionSyntax } part) given = part.Expression;
                else break;
            }

            if (FieldOf(given, from) is { } field) return FieldsOf(type).Any(f => "." + f.Name == field) ? field : null; // not a type: Task.Run(...)
            if (given is not IdentifierNameSyntax { Identifier: { ValueText: var name } } || BodyOf(from) is not { } body) return null;
            if (SetTo(given) is { } set && set is not ObjectCreationExpressionSyntax && FieldsOf(type).Any(f => Mentions(set, f.Name))) return "." + FieldsOf(type).First(f => Mentions(set, f.Name)).Name;
            foreach (var node in body.DescendantNodes())
            {
                var into = node switch
                {
                    AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax element } put when Mentions(put.Right, name) => element.Expression,
                    AssignmentExpressionSyntax keep when keep.Right.ToString() == name => keep.Left,
                    AssignmentExpressionSyntax take when take.Left.ToString() == name && FieldsOf(type).Any(f => f.Name == Last(take.Right.ToString())) => take.Right,
                    InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "TryAdd" or "Add" or "Enqueue" or "AddOrUpdate" or "GetOrAdd" } } } add } call when call.ArgumentList.Arguments.Any(a => Mentions(a.Expression, name)) => add.Expression,
                    _ => null,
                };
                if (into is not null && FieldOf(into, from) is { } holder) return holder;
            }

            if (TypeOf(given, type) is not { } declared || !declared.Contains("TaskCompletionSource")) return null;
            var can = FieldsOf(type).Where(f => f.Type.Contains(declared.TrimEnd('?'))).ToList();
            return can.Count == 1 ? "." + can[0].Name : null;
        }

        static bool Mentions(SyntaxNode node, string name) => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(n => n.Identifier.ValueText == name);

        /// <summary>"source.TrySetResult(reply)" where source was taken out of the field: _pending.TryRemove(id, out var source).</summary>
        static bool IsFrom(InvocationExpressionSyntax call, string field)
        {
            if (call.Expression is not MemberAccessExpressionSyntax { Expression: var on }) return false;
            while (on is MemberAccessExpressionSyntax { Expression: not ThisExpressionSyntax } part) on = part.Expression;
            if (on is not IdentifierNameSyntax { Identifier: { ValueText: var name } } || name == field || BodyOf(call) is not { } body) return false;
            return body.DescendantNodes().Any(n => n switch
            {
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax taken } take => Mentions(taken.Expression, field) && take.ArgumentList.Arguments.Any(a => a.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) &&
                    (a.Expression is DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax d } ? d.Identifier.ValueText : a.Expression.ToString()) == name),
                VariableDeclaratorSyntax { Initializer: { } first } v => v.Identifier.ValueText == name && Mentions(first.Value, field),
                AssignmentExpressionSyntax set => set.Left.ToString() == name && Mentions(set.Right, field),
                ForEachStatementSyntax each => each.Identifier.ValueText == name && Mentions(each.Expression, field),
                IsPatternExpressionSyntax its => Mentions(its.Expression, field) && its.Pattern.DescendantNodes().OfType<SingleVariableDesignationSyntax>().Any(d => d.Identifier.ValueText == name),
                _ => false,
            });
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
            var key = body is null ? null : KeptUnder(made, kept, body);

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

                if (due is null) return new Limit(member, file, LineOf(made), "makes a timer that is started elsewhere", then) { Key = key };
                bool repeats = again is not null && Value(again, file, member.Type) is > 0;
                return new Limit(member, file, LineOf(made), $"starts a timer of {Say(due, file, member.Type)}{(repeats ? $", then every {Say(again!, file, member.Type)}" : "")}", then) { Repeats = repeats, Key = key };
            }

            // System.Timers.Timer and the timers of a window: the time is a property, the method an event.
            var sets = body?.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => a.Left is MemberAccessExpressionSyntax m && (m.Expression.ToString() == kept || m.Expression.Span.Contains(made.Span))).ToList() ?? new List<AssignmentExpressionSyntax>();
            var handler = sets.FirstOrDefault(a => a.IsKind(SyntaxKind.AddAssignmentExpression) && ((MemberAccessExpressionSyntax)a.Left).Name.Identifier.ValueText is "Elapsed" or "Tick")?.Right;
            if (handler is null || Handed(handler, file) is not { } tells) return null;
            var time = sets.FirstOrDefault(a => ((MemberAccessExpressionSyntax)a.Left).Name.Identifier.ValueText == "Interval")?.Right ??
                made.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>().FirstOrDefault(a => a.Left.ToString() == "Interval")?.Right ?? arguments.FirstOrDefault(a => Value(a, file, member.Type) is > 0);
            if (time is null) return null;
            bool once = body!.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.Left.ToString().EndsWith("AutoReset", StringComparison.Ordinal) && a.Right.IsKind(SyntaxKind.FalseLiteralExpression));
            return new Limit(member, file, LineOf(made), $"starts a timer of {Say(time, file, member.Type)}{(once ? "" : " that comes again and again")}", tells) { Repeats = !once, Key = key };
        }

        /// <summary>The name in "AddTimer(Commands.START, timer)" or "_timers[Commands.START] = timer", or the field that holds it.</summary>
        static string? KeptUnder(ObjectCreationExpressionSyntax made, string? kept, MemberDeclarationSyntax body)
        {
            bool Is(ExpressionSyntax given) => given == made || (kept is not null && given.ToString() == kept);
            foreach (var node in body.DescendantNodes())
            {
                if (node is InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: > 1 } given } } && given.Any(a => Is(a.Expression)) &&
                    given.Where(a => !Is(a.Expression)).Select(a => KeyOf(a.Expression)).FirstOrDefault(k => k is not null) is { } key) return key;
                if (node is AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } index } } } set && Is(set.Right) && KeyOf(index[0].Expression) is { } at) return at;
            }

            return made.Ancestors().OfType<AssignmentExpressionSyntax>().FirstOrDefault(a => a.Right == made) is { } to ? FieldOf(to.Left, made) : null;
        }

        /// <summary>A field of the own class, as "._done"; null for a variable of the method.</summary>
        static string? FieldOf(ExpressionSyntax given, SyntaxNode from)
        {
            if (given is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m) return "." + m.Name.Identifier.ValueText;
            if (given is not IdentifierNameSyntax { Identifier: { ValueText: var name } }) return null;
            var body = from.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
            return body is not null && body.DescendantNodes().Any(n => (n is VariableDeclaratorSyntax v && v.Identifier.ValueText == name) || (n is ParameterSyntax p && p.Identifier.ValueText == name)) ? null : "." + name;
        }

        /// <summary>
        /// The name something is kept under, the same for all who write it: "Commands.START", "\"START\"", "Commands.START+Id". Null when
        /// only the running program knows it.
        /// </summary>
        static string? KeyOf(ExpressionSyntax given, int depth = 0)
        {
            switch (given)
            {
                case LiteralExpressionSyntax text when text.IsKind(SyntaxKind.StringLiteralExpression):
                    return "\"" + text.Token.ValueText + "\"";
                case ParenthesizedExpressionSyntax inner:
                    return KeyOf(inner.Expression, depth);
                case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax or MemberAccessExpressionSyntax } constant:
                    string name = constant.Name.Identifier.ValueText, owner = Last(constant.Expression.ToString());
                    return char.IsUpper(name[0]) && char.IsUpper(owner[0]) ? owner + "." + name : null;
                case BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression):
                    return KeyOf(sum.Left, depth) is { } first ? first + "+" + (KeyOf(sum.Right, depth) ?? Last(sum.Right.ToString())) : null;
                case IdentifierNameSyntax local when depth == 0:
                    var values = local.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault()?.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                        .Where(v => v.Identifier.ValueText == local.Identifier.ValueText && v.Initializer is not null).ToList();
                    return values?.Count == 1 ? KeyOf(values[0].Initializer!.Value, 1) : null;
                default:
                    return null;
            }
        }

        static string? NameOf(InvocationExpressionSyntax call) => call.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax m => m.Name.Identifier.ValueText,
            IdentifierNameSyntax n => n.Identifier.ValueText,
            _ => null,
        };

        /// <summary>What a method is called on: "_done" of "_done.Set()", "this._done.Set()" and "_done?.Set()".</summary>
        static string? On(InvocationExpressionSyntax call)
        {
            var on = call.Expression is MemberAccessExpressionSyntax m ? m.Expression : call.Expression is MemberBindingExpressionSyntax ? (call.Parent as ConditionalAccessExpressionSyntax)?.Expression : null;
            return on is null ? null : Last(on.ToString());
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

        string Say(ExpressionSyntax from, string file, string type)
        {
            var text = Short(from);
            if (Value(from, file, type) is not { } ms) return $"`{text}`" + (TypeOf(from, type) is "int" or "long" or "uint" or "double" ? " ms" : "");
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
