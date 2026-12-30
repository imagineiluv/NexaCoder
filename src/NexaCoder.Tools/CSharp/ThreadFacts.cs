using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What a question about threads, speed or faults has to know of the code it names: the locks and what happens while they are held,
    /// work that nobody waits for, waiting, and fields that several threads use; values that nobody looks at, methods that nobody calls and
    /// errors of which only the message is kept. A model that reads a class of ten thousand lines in pieces does not see that a lock in
    /// one part waits for a device in another. Only the syntax is read: facts, no verdicts.
    /// </summary>
    internal sealed class ThreadFacts
    {
        const int MaxReach = 600;  // members that are looked at behind one lock
        const int MaxCalls = 5;
        const int MaxHeld = 3;
        const int FirstLocks = 3;
        const int MaxPerKind = 6;

        enum Kind
        {
            Lock,
            Lost,
            Wait,
            Data,
            AsyncVoid,
            Loop,
            Swallowed,
            OnlyFirst,
            OnlyMessage,
        }

        sealed class Fact
        {
            public Fact(Kind kind, string text, int line, int endLine)
            {
                Kind = kind;
                Text = text;
                Line = line;
                EndLine = endLine;
            }

            public Kind Kind { get; }
            public string Text { get; }
            public int Line { get; }
            public int EndLine { get; }

            /// <summary>In work that another thread does.</summary>
            public bool Elsewhere { get; set; }
        }

        sealed class Use
        {
            public Use(string name, string member, bool writes, bool locked, bool elsewhere, int line)
            {
                Name = name;
                Member = member;
                Writes = writes;
                Locked = locked;
                Elsewhere = elsewhere;
                Line = line;
            }

            public string Name { get; }
            public string Member { get; }
            public bool Writes { get; }
            public bool Locked { get; }
            public bool Elsewhere { get; }
            public int Line { get; }
        }

        readonly CallGraph _graph;
        readonly Func<string, string> _read;
        readonly Func<string, string> _display;
        readonly Dictionary<string, List<Fact>> _facts = new(StringComparer.Ordinal);
        readonly Dictionary<string, SyntaxNode> _roots = new(StringComparer.Ordinal);

        /// <param name="read">The text of a file.</param>
        public ThreadFacts(CallGraph graph, Func<string, string> read, Func<string, string> display)
        {
            _graph = graph;
            _read = read;
            _display = display;
        }

        /// <summary>The facts about some members, or "" when there are none.</summary>
        /// <param name="types">Classes that are asked about as a whole: their fields are looked at too.</param>
        /// <param name="faults">The question is about faults: they come before the threads.</param>
        public string Write(IReadOnlyList<CallGraph.Member> members, IReadOnlyList<string> types, int maxTokens, CancellationToken cancellationToken, bool faults = false)
        {
            _named.Clear();
            var found = members.Distinct().Where(m => !_graph.IsSingleton(m)).SelectMany(m => FactsOf(m).Select(f => (Member: m, f.File, f.Fact))).ToList();
            var lines = new List<string>();

            // The classes the question names come before what they call.
            var locks = found.Where(f => f.Fact.Kind == Kind.Lock).OrderByDescending(f => types.Contains(f.Member.Type)).ThenByDescending(f => f.Fact.EndLine - f.Fact.Line).ToList();
            if (!faults) AddLocks(locks.Take(FirstLocks));
            AddUncalled();

            foreach (var kind in faults ? new[] { Kind.OnlyFirst, Kind.OnlyMessage, Kind.Swallowed, Kind.AsyncVoid, Kind.Lost, Kind.Loop, Kind.Wait }
                : new[] { Kind.Lost, Kind.Wait, Kind.AsyncVoid, Kind.Loop, Kind.OnlyFirst, Kind.OnlyMessage, Kind.Swallowed })
            {
                var some = found.Where(f => f.Fact.Kind == kind).ToList();
                foreach (var same in some.GroupBy(f => f.Fact.Text).OrderByDescending(g => g.Any(f => types.Contains(f.Member.Type))).ThenByDescending(g => g.Count()).Take(kind is Kind.Swallowed or Kind.OnlyMessage ? 1 : MaxPerKind / 2))
                {
                    lines.Add($"{string.Join(", ", same.Take(3).Select(f => $"{f.Member} ({At(f.File, f.Fact.Line)})"))}{(same.Count() > 3 ? $" and {same.Count() - 3} more places" : "")}: {same.Key}");
                }
            }

            if (faults) AddLocks(locks.Take(FirstLocks));
            foreach (var type in types) lines.AddRange(SharedFields(type).Take(MaxPerKind));
            AddLocks(locks.Skip(FirstLocks).Take(MaxPerKind));

            var text = new StringBuilder();
            int used = 0, left = 0;
            foreach (var line in lines)
            {
                int tokens = TokenEstimator.Estimate(line) + 3;
                if (used + tokens > maxTokens)
                {
                    left++;
                    continue;
                }

                used += tokens;
                text.Append("- ").Append(line).Append('\n');
            }

            if (left > 0) text.Append($"- ... and {left} more\n");
            return text.ToString().TrimEnd();

            void AddUncalled()
            {
                var none = Uncalled(types, cancellationToken);
                if (none.Count > 0) lines.Add($"nothing in the code (tests left out) calls or names {string.Join(", ", none.Take(MaxPerKind).Select(m => $"{m} ({At(m.Parts[0].File, m.Parts[0].Entry.Line)})"))}{(none.Count > MaxPerKind ? $" and {none.Count - MaxPerKind} more" : "")}: what {(none.Count == 1 ? "it does" : "they do")} never happens");
            }

            void AddLocks(IEnumerable<(CallGraph.Member Member, string File, Fact Fact)> some)
            {
                foreach (var (member, file, fact) in some)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int length = fact.EndLine - fact.Line - 1;
                    lines.Add($"{member} ({At(file, fact.Line)}): {fact.Text}{(length > 1 ? $" around {length} lines" : "")}{Held(member, file, fact, cancellationToken)}");
                }
            }
        }

        readonly HashSet<string> _named = new(StringComparer.Ordinal);

        /// <summary>The whole path once, then the name of the file.</summary>
        string At(string file, int line) => $"{(_named.Add(file) ? _display(file) : System.IO.Path.GetFileName(file))}:{line}";

        /// <summary>What is called while a lock is held, and what waiting, data access and other locks that leads to.</summary>
        string Held(CallGraph.Member member, string file, Fact held, CancellationToken cancellationToken)
        {
            var away = Facts(file).Where(f => f.Kind == Kind.Lost).ToList(); // another thread does it, without the lock
            var direct = _graph.StepsOf(member).Where(s => !s.Hands && s.Line >= held.Line && s.Line <= held.EndLine && !away.Any(a => a.Line <= s.Line && a.EndLine >= s.Line && a.Line > held.Line))
                .SelectMany(s => s.To).Distinct().ToList();
            var inside = Facts(file).Where(f => f != held && f.Kind is Kind.Lock or Kind.Wait or Kind.Data && f.Line >= held.Line && f.Line <= held.EndLine && !f.Elsewhere).Select(f => $"{f.Text} (line {f.Line})").ToList();

            var seen = new HashSet<CallGraph.Member>(direct) { member };
            var queue = new Queue<CallGraph.Member>(direct);
            var reached = new List<(CallGraph.Member In, string File, Fact Fact)>();
            while (queue.Count > 0 && seen.Count < MaxReach)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = queue.Dequeue();
                var facts = FactsOf(next).ToList();
                if (!_graph.IsSingleton(next)) reached.AddRange(facts.Where(f => f.Fact.Kind is Kind.Lock or Kind.Wait or Kind.Data && !f.Fact.Elsewhere).Select(f => (next, f.File, f.Fact)));
                foreach (var step in _graph.StepsOf(next))
                {
                    if (step.Hands || step.Event is not null || facts.Any(f => f.Fact.Kind == Kind.Lost && f.Fact.Line <= step.Line && f.Fact.EndLine >= step.Line)) continue;
                    foreach (var to in step.To) if (seen.Add(to)) queue.Enqueue(to);
                }
            }

            var said = new StringBuilder();

            // What much hangs on first: a getter in a lock says nothing.
            direct = direct.Where(d => !_graph.IsSingleton(d)).OrderByDescending(d => _graph.Reach(d)).ToList();
            if (direct.Count > 0) said.Append("; while it is held it calls ").Append(string.Join(", ", direct.Take(MaxCalls))).Append(direct.Count > MaxCalls ? $" and {direct.Count - MaxCalls} more" : "");
            if (inside.Count > 0) said.Append("; in it: ").Append(string.Join(", ", inside.Distinct().Take(MaxHeld)));

            // Waiting first: that is what keeps the others out.
            var far = reached.GroupBy(r => r.Fact.Kind).OrderBy(g => g.Key == Kind.Wait ? 0 : g.Key == Kind.Lock ? 1 : 2)
                .SelectMany(g => g.GroupBy(r => r.Fact.Text).Select(t => t.First()).Take(2)).Take(MaxHeld)
                .Select(r => $"{r.Fact.Text} in {r.In} ({At(r.File, r.Fact.Line)})").ToList();
            if (far.Count > 0) said.Append("; these calls can lead to ").Append(string.Join(", ", far));
            return said.ToString();
        }

        /// <summary>
        /// Methods of some classes whose name stands nowhere but where they are written. One that another program can use, that a library
        /// calls through an interface, or that is found by a name made when the program runs, is left out: only what is sure is said.
        /// </summary>
        internal List<CallGraph.Member> Uncalled(IReadOnlyList<string> types, CancellationToken cancellationToken)
        {
            var may = new Dictionary<string, List<CallGraph.Member>>(StringComparer.Ordinal);
            foreach (var type in types)
            {
                foreach (var member in _graph.MembersOf(type).Where(m => m.Parts.Count == 1 && m.Parts[0].Entry.Kind == "method" && m.Name is not ("Main" or "Dispose" or "InitializeComponent")))
                {
                    if (Root(member.Parts[0].File).DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.ValueText == member.Name && LineOf(m.Identifier) >= member.Parts[0].Entry.Line && LineOf(m.Identifier) <= member.Parts[0].Entry.EndLine) is not { } method) continue;
                    if (method.AttributeLists.Count > 0 || method.ExplicitInterfaceSpecifier is not null || method.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword) || m.IsKind(SyntaxKind.PartialKeyword) || m.IsKind(SyntaxKind.AbstractKeyword) || m.IsKind(SyntaxKind.VirtualKeyword))) continue;
                    if (method.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword)) && (IsOpen(method) || _graph.HasForeignBase(type) || _graph.FindsUnknownNames)) continue;
                    if (_graph.CallersOf(member, cancellationToken).Count > 0) continue;
                    if (!may.TryGetValue(member.Name, out var same)) may[member.Name] = same = new List<CallGraph.Member>();
                    same.Add(member);
                }
            }

            foreach (var name in may.Where(m => m.Value.Count > 1).Select(m => m.Key).ToList()) may.Remove(name);
            if (may.Count == 0) return new List<CallGraph.Member>();
            var times = may.Keys.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
            foreach (var file in _graph.Sources.Concat(_graph.Screens).Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = _read(file);
                foreach (var name in may.Keys.Where(n => times[n] < 2))
                {
                    for (int at = text.IndexOf(name, StringComparison.Ordinal); at >= 0 && times[name] < 2; at = text.IndexOf(name, at + name.Length, StringComparison.Ordinal))
                    {
                        if ((at == 0 || !IsWord(text[at - 1])) && (at + name.Length == text.Length || !IsWord(text[at + name.Length]))) times[name]++;
                    }
                }
            }

            return may.Where(m => times[m.Key] < 2).Select(m => m.Value[0]).OrderByDescending(m => m.Parts[0].Entry.EndLine - m.Parts[0].Entry.Line).ToList();

            static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

            // Another program may use this one as a library.
            static bool IsOpen(MethodDeclarationSyntax method) => method.Ancestors().OfType<TypeDeclarationSyntax>().All(t => t.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)));
        }

        /// <summary>Fields of a class that one part sets without a lock while another thread, or code with a lock, uses them.</summary>
        IEnumerable<string> SharedFields(string type)
        {
            var parts = _graph.Types(type).Select(t => t.File).Distinct()
                .SelectMany(f => Root(f).DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.Identifier.ValueText == type).Select(t => (File: f, Type: t))).ToList();
            var fields = new HashSet<string>(parts.SelectMany(p => p.Type.Members.OfType<FieldDeclarationSyntax>())
                .Where(f => !f.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword) || m.IsKind(SyntaxKind.VolatileKeyword)))
                .Where(f => !f.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword)) || Collection.IsMatch(f.Declaration.Type.ToString()))
                .Where(f => !Safe.IsMatch(f.Declaration.Type.ToString()))
                .SelectMany(f => f.Declaration.Variables).Select(v => v.Identifier.ValueText));
            if (fields.Count == 0) yield break;

            var uses = parts.SelectMany(p => p.Type.DescendantNodes().OfType<IdentifierNameSyntax>().Where(n => fields.Contains(n.Identifier.ValueText)).Select(n => (p.File, Use: Used(n))))
                .Where(u => u.Use is not null).ToList();
            foreach (var field in uses.GroupBy(u => u.Use!.Name).OrderByDescending(g => g.Any(u => u.Use!.Writes && (u.Use.Locked || u.Use.Elsewhere))).ThenByDescending(g => g.Select(u => u.Use!.Member).Distinct().Count()))
            {
                var bare = field.Where(u => u.Use!.Writes && !u.Use.Locked).ToList();
                if (bare.Count == 0) continue;
                var other = field.Where(u => !bare.Contains(u) && (u.Use!.Elsewhere != bare[0].Use!.Elsewhere || u.Use.Locked)).ToList();
                if (other.Count == 0) continue;
                var there = other.OrderByDescending(u => u.Use!.Writes).ThenByDescending(u => u.Use!.Elsewhere).First();
                yield return $"field {type}.{field.Key}: set without a lock in {bare[0].Use!.Member} ({At(bare[0].File, bare[0].Use!.Line)}), " +
                    $"{(there.Use!.Writes ? "set" : "read")} {(there.Use.Elsewhere ? "by another thread" : "under a lock")} in {there.Use.Member} ({At(there.File, there.Use.Line)})";
            }
        }

        static readonly Regex Collection = new(@"\b(?:List|Dictionary|Queue|Stack|HashSet|SortedList|SortedDictionary|LinkedList|ArrayList|Hashtable)\b", RegexOptions.CultureInvariant);
        static readonly Regex Safe = new(@"\b(?:Concurrent\w+|BlockingCollection|Lazy|ThreadLocal|AsyncLocal|CancellationTokenSource|ManualResetEvent\w*|AutoResetEvent|Semaphore\w*|Mutex|Timer|Thread|Task)\b", RegexOptions.CultureInvariant);
        static readonly Regex Changes = new(@"^(?:Add|AddRange|Remove|RemoveAt|RemoveAll|Clear|Enqueue|Dequeue|Push|Pop|Insert)$", RegexOptions.CultureInvariant);

        static Use? Used(IdentifierNameSyntax name)
        {
            // Of "other.Name" the field of another object, or of "Name = 1" in an object that is made.
            if (name.Parent is MemberAccessExpressionSyntax { Expression: not ThisExpressionSyntax } access && access.Name == name) return null;
            if (name.Parent is NameEqualsSyntax or NameColonSyntax || (name.Parent is AssignmentExpressionSyntax set && set.Left == name && set.Parent is InitializerExpressionSyntax)) return null;
            var around = name.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
            var member = around switch
            {
                MethodDeclarationSyntax m => m.Identifier.ValueText,
                PropertyDeclarationSyntax p => p.Identifier.ValueText,
                _ => null, // a constructor: no other thread has the object yet
            };
            if (member is null || (around is MethodDeclarationSyntax { Identifier: { ValueText: "Dispose" } })) return null;

            ExpressionSyntax whole = name.Parent is MemberAccessExpressionSyntax self && self.Name == name ? self : name;
            bool writes = whole.Parent switch
            {
                AssignmentExpressionSyntax a => a.Left == whole,
                PostfixUnaryExpressionSyntax => true,
                PrefixUnaryExpressionSyntax u => u.IsKind(SyntaxKind.PreIncrementExpression) || u.IsKind(SyntaxKind.PreDecrementExpression),
                ArgumentSyntax a => !a.RefKindKeyword.IsKind(SyntaxKind.None) && !a.RefKindKeyword.IsKind(SyntaxKind.InKeyword),
                MemberAccessExpressionSyntax m => m.Parent is InvocationExpressionSyntax && Changes.IsMatch(m.Name.Identifier.ValueText),
                ElementAccessExpressionSyntax e => e.Parent is AssignmentExpressionSyntax a && a.Left == e,
                _ => false,
            };
            return new Use(name.Identifier.ValueText, member, writes, name.Ancestors().Any(a => a is LockStatementSyntax), IsElsewhere(name), LineOf(name));
        }

        IEnumerable<(string File, Fact Fact)> FactsOf(CallGraph.Member member) =>
            member.Parts.SelectMany(p => Facts(p.File).Where(f => f.Line >= p.Entry.Line && f.Line <= p.Entry.EndLine).Select(f => (p.File, f)));

        List<Fact> Facts(string file)
        {
            if (_facts.TryGetValue(file, out var known)) return known;
            var found = new List<Fact>();
            foreach (var node in Root(file).DescendantNodes())
            {
                var fact = node switch
                {
                    LockStatementSyntax l => new Fact(Kind.Lock, $"lock ({Short(l.Expression)})", LineOf(l), EndOf(l)),
                    InvocationExpressionSyntax call => OfCall(call),
                    MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Result" } } } result when IsTask(result.Expression) =>
                        new Fact(Kind.Wait, $"{Short(result)} blocks until the task is done", LineOf(result), EndOf(result)),
                    MethodDeclarationSyntax m when m.Modifiers.Any(x => x.IsKind(SyntaxKind.AsyncKeyword)) && m.ReturnType.ToString() == "void" && !m.DescendantNodes().OfType<TryStatementSyntax>().Any() =>
                        new Fact(Kind.AsyncVoid, "async void without try: an exception in it ends the program", LineOf(m.Identifier), LineOf(m.Identifier)),
                    WhileStatementSyntax { Condition: LiteralExpressionSyntax { Token: { ValueText: "true" } } } loop when !Rests(loop) => new Fact(Kind.Loop, "endless loop without waiting", LineOf(loop), LineOf(loop)),
                    CatchClauseSyntax { Declaration: { } caught } handler when KeepsOnlyMessage(handler, caught.Identifier.ValueText) =>
                        new Fact(Kind.OnlyMessage, "of an error only the message is kept, not where it came from (use the whole exception)", LineOf(handler), LineOf(handler)),
                    ElementAccessExpressionSyntax first when OnlyFirst(first) is { } several => new Fact(Kind.OnlyFirst, $"only the first of {several} is used: when several come at once, nobody looks at the others", LineOf(first), LineOf(first)),
                    CatchClauseSyntax { Block: { Statements: { Count: 0 } } } empty => new Fact(Kind.Swallowed, "empty catch: the error is not seen", LineOf(empty), LineOf(empty)),
                    _ => null,
                };
                if (fact is null) continue;
                fact.Elsewhere = IsElsewhere(node);
                found.Add(fact);
            }

            return _facts[file] = found;
        }

        /// <summary>catch (Exception ex) { Log(ex.Message); }: not one that throws again, and not a message for the user.</summary>
        static bool KeepsOnlyMessage(CatchClauseSyntax handler, string name)
        {
            if (name.Length == 0 || handler.Block.DescendantNodes().Any(n => n is ThrowStatementSyntax or ThrowExpressionSyntax)) return false;
            var uses = handler.Block.DescendantNodes().OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == name).ToList();
            return uses.Count > 0 && uses.All(u => u.Parent is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Message" } } } message && message.Expression == u &&
                message.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is MemberAccessExpressionSyntax log && Logs.IsMatch(log.ToString())));
        }

        static readonly Regex Logs = new(@"(?:^|[._])(?:[Ll]og\w*|LOG|Trace|Debug)\b.*\.\w+$|\.(?:Write)?(?:Log|Error|Warn)\w*$", RegexOptions.CultureInvariant);

        // The one row of a query, the head of a grid, the bytes of a message: the first is meant.
        static readonly Regex Single = new(@"^(?:Rows|Columns|Tables|Cells|Bytes|Groups|Selected\w*|Controls|Series|ChartAreas|Args|Arguments|InnerExceptions|\w*Address\w*|\w*Lines|\w*Args|\w*Styles)$", RegexOptions.CultureInvariant);

        /// <summary>
        /// "data.Children[0]" of a parameter, in a method that uses the collection in no other way: no loop, no count, no other index.
        /// Not "message.Items[0][2]", a way through a tree.
        /// </summary>
        static string? OnlyFirst(ElementAccessExpressionSyntax first)
        {
            if (first.ArgumentList.Arguments.Count != 1 || first.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax { Token: { ValueText: "0" } } || first.Parent is ElementAccessExpressionSyntax) return null;
            if (first.Expression is not MemberAccessExpressionSyntax several || Single.IsMatch(several.Name.Identifier.ValueText) || !Regex.IsMatch(several.Name.Identifier.ValueText, "(?:s|List|Children|Data)$", RegexOptions.CultureInvariant)) return null;
            ExpressionSyntax root = several;
            while (root is MemberAccessExpressionSyntax part) root = part.Expression;
            if (root is not IdentifierNameSyntax { Identifier: { ValueText: var name } } || first.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is not { } method || method.ParameterList.Parameters.All(p => p.Identifier.ValueText != name)) return null;
            if (first.Ancestors().TakeWhile(a => a is ExpressionSyntax).OfType<AssignmentExpressionSyntax>().Any(a => a.Left.Span.Contains(first.Span))) return null; // set, not read
            var text = several.ToString();
            var all = method.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Where(m => m.ToString() == text).ToList();
            return all[0] == several && all.All(m => m.Parent is ElementAccessExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } index } } at && at.Expression == m && index[0].ToString() == "0") ? text : null;
        }

        static Fact? OfCall(InvocationExpressionSyntax call)
        {
            var name = call.Expression switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
                _ => null,
            };
            if (name is null) return null;
            var on = call.Expression is MemberAccessExpressionSyntax access ? access.Expression.ToString() : "";
            var arguments = call.ArgumentList.Arguments;
            Fact Make(Kind kind, string text) => new(kind, text, LineOf(call), EndOf(call));

            if (IsStart(on, name) && IsDropped(call))
            {
                bool caught = call.DescendantNodes().OfType<TryStatementSyntax>().Any();
                return Make(Kind.Lost, $"{Last(on)}.{name} that nobody waits for: the order of several is open{(caught || name == "QueueUserWorkItem" ? "" : ", an exception in it is not seen")}");
            }

            if (name == "BeginInvoke" && arguments.Count >= 2 && arguments[arguments.Count - 2].Expression.IsKind(SyntaxKind.NullLiteralExpression) && IsDropped(call))
            {
                return Make(Kind.Lost, "BeginInvoke without EndInvoke: the order of several is open, an exception in it is not seen");
            }

            if (name == "Sleep" && Last(on) == "Thread") return Make(Kind.Wait, $"Thread.Sleep({Short(call.ArgumentList.Arguments.FirstOrDefault())})");
            if (name is "WaitOne" or "WaitAll" or "WaitAny" || (name == "Wait" && !on.EndsWith("Monitor", StringComparison.Ordinal))) return Make(Kind.Wait, $"{Short(call.Expression)}({Short(arguments.FirstOrDefault())}) blocks");
            if (name == "GetResult" && on.EndsWith("GetAwaiter()", StringComparison.Ordinal)) return Make(Kind.Wait, "GetAwaiter().GetResult() blocks until the task is done");
            if (name == "Join" && arguments.Count <= 1 && Regex.IsMatch(on, "[Tt]hread|[Ww]orker", RegexOptions.CultureInvariant)) return Make(Kind.Wait, $"{Short(call.Expression)}() blocks until the thread ends");
            if (name == "Invoke" && (on.EndsWith("Dispatcher", StringComparison.Ordinal) || arguments.FirstOrDefault()?.Expression is AnonymousFunctionExpressionSyntax or ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier: { ValueText: "MethodInvoker" or "Action" } } }))
            {
                return Make(Kind.Wait, "Invoke waits for the screen's thread");
            }

            return name is "ExecuteNonQuery" or "ExecuteReader" or "ExecuteScalar" or "SaveChanges" || (name == "Fill" && Last(on).IndexOf("adapter", StringComparison.OrdinalIgnoreCase) >= 0)
                ? Make(Kind.Data, $"database access ({name})") : null;
        }

        static bool IsStart(string on, string name) => (name == "Run" && Last(on) == "Task") || (name == "StartNew" && Last(on) == "Factory") || (name is "QueueUserWorkItem" or "UnsafeQueueUserWorkItem" && Last(on) == "ThreadPool");

        /// <summary>Its result goes nowhere: a statement of its own, or "_ = Task.Run(...)".</summary>
        static bool IsDropped(InvocationExpressionSyntax call) => call.Parent is ExpressionStatementSyntax or AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier: { ValueText: "_" } } };

        static bool IsTask(ExpressionSyntax on) => on switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m } => m.Name.Identifier.ValueText.EndsWith("Async", StringComparison.Ordinal) || (m.Name.Identifier.ValueText == "Run" && m.Expression.ToString() == "Task"),
            InvocationExpressionSyntax { Expression: IdentifierNameSyntax n } => n.Identifier.ValueText.EndsWith("Async", StringComparison.Ordinal),
            IdentifierNameSyntax i => Regex.IsMatch(i.Identifier.ValueText, "^_?[Tt]ask|Task$", RegexOptions.CultureInvariant),
            _ => false,
        };

        /// <summary>A loop that waits for something each time, or leaves.</summary>
        static bool Rests(WhileStatementSyntax loop) => loop.DescendantNodes().Any(n => n is AwaitExpressionSyntax or ReturnStatementSyntax or BreakStatementSyntax ||
            (n is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m } && Regex.IsMatch(m.Name.Identifier.ValueText, "Sleep|Wait|Take|Accept|Receive|Read|Join|Delay", RegexOptions.CultureInvariant)));

        /// <summary>In a lambda that is handed to Task.Run or a thread.</summary>
        static bool IsElsewhere(SyntaxNode node) => node.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().Any(l => l.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: var taker } } && taker switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m } => IsStart(m.Expression.ToString(), m.Name.Identifier.ValueText),
            ObjectCreationExpressionSyntax made => Regex.IsMatch(made.Type.ToString(), @"\b(?:Thread|Timer|Task)$", RegexOptions.CultureInvariant),
            _ => false,
        });

        SyntaxNode Root(string file) => _roots.TryGetValue(file, out var root) ? root : _roots[file] = CSharpStructure.Parse(_read(file)).GetRoot();

        static string Last(string name) => name.Substring(name.LastIndexOf('.') + 1);

        static string Short(SyntaxNode? node)
        {
            var text = Regex.Replace(node?.ToString() ?? "", @"\s+", " ");
            return text.Length <= 60 ? text : text.Substring(0, 57) + "...";
        }

        static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        static int LineOf(SyntaxToken token) => token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        static int EndOf(SyntaxNode node) => node.GetLocation().GetLineSpan().EndLinePosition.Line + 1;
    }
}
