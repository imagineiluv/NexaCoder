using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What calls what in a repository, put together from the calls of each file (<see cref="CodeCalls"/>): through interfaces to the
    /// classes behind them, through events to the methods that take them, and to methods that are found by their names or attributes
    /// and then called. What cannot be told from the code is left out.
    /// </summary>
    internal sealed class CallGraph
    {
        const int MaxBases = 6;
        const int MaxFound = 8; // methods one lookup by name can mean; with more, the name says nothing
        const int UsualCallers = 8;
        const int MaxTakers = 5; // of an object that is sent, where nothing says who gets it

        static readonly Regex SendsWith = new(@"Publish|Send|Raise|Post|Dispatch|Notify|Emit|Fire|Trigger|Broadcast|Enqueue|Handle|Message|Event", RegexOptions.CultureInvariant);

        readonly SymbolIndex _index;
        readonly IReadOnlyList<string> _sources;
        readonly Dictionary<string, List<(string File, SymbolIndex.Entry Entry)>> _types = new(StringComparer.Ordinal);
        readonly Dictionary<(string Type, string Name), Member> _members = new();
        readonly Dictionary<string, List<Member>> _byName = new(StringComparer.Ordinal);
        readonly Dictionary<string, HashSet<string>> _bases = new(StringComparer.Ordinal);
        readonly Dictionary<string, HashSet<string>> _derived = new(StringComparer.Ordinal);

        // Asked again and again for the callers of a whole repository.
        readonly Dictionary<string, List<Member>> _byType = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<(int First, int Last, Member In)>> _around = new(StringComparer.Ordinal);
        readonly Dictionary<string, IReadOnlyList<string>> _allDerived = new(StringComparer.Ordinal);
        readonly Dictionary<(string? Type, bool Own, string Name), (IReadOnlyList<Member> To, bool ByName)> _targets = new();
        readonly Dictionary<Member, string?> _results = new();
        Dictionary<Member, List<Place>>? _callers;
        Dictionary<string, List<(Member Taker, Place At, string? Owner)>>? _takers;
        Dictionary<(string Service, string Class), Place>? _registered;
        Dictionary<string, List<Member>>? _marked;

        /// <param name="index">Refreshed for <paramref name="sources"/>.</param>
        /// <param name="sources">The files to look in: those that may be read, without generated ones and tests.</param>
        public CallGraph(SymbolIndex index, IReadOnlyList<string> sources, CancellationToken cancellationToken)
        {
            _index = index;
            _sources = sources;
            foreach (var file in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in index.Entries(file))
                {
                    if (entry.IsType)
                    {
                        if (entry.Kind != "extension") List(_types, entry.Name).Add((file, entry));
                        continue;
                    }

                    if (entry.Kind is not ("method" or "property" or "ctor")) continue;
                    var type = Last(entry.Container);
                    var key = (type, entry.Kind == "ctor" ? ".ctor" : entry.Name);
                    if (!_members.TryGetValue(key, out var member))
                    {
                        _members[key] = member = new Member(type, key.Item2);
                        List(_byName, key.Item2).Add(member);
                        List(_byType, type).Add(member);
                    }

                    member.Parts.Add((file, entry));
                    List(_around, file).Add((entry.Line, entry.EndLine, member));
                }

                foreach (var (type, @base) in index.Calls(file).Bases)
                {
                    Set(_bases, type).Add(@base);
                    Set(_derived, @base).Add(type);
                }
            }
        }

        /// <summary>A method, property or constructor by its type and name; overloads and the parts of a partial class are one.</summary>
        public sealed class Member
        {
            public Member(string type, string name)
            {
                Type = type;
                Name = name;
            }

            public string Type { get; }
            public string Name { get; }
            public List<(string File, SymbolIndex.Entry Entry)> Parts { get; } = new();
            public string File => Parts[0].File;
            public int Line => Parts[0].Entry.Line;
            public override string ToString() => Name == ".ctor" ? "new " + Type : Type + "." + Name;
        }

        /// <param name="In">The member around it, null outside of one (a field with a value).</param>
        /// <param name="How">How the call is made when it is no plain one: "with GetMethod, by its name".</param>
        public sealed record Place(string File, int Line, Member? In, string? How = null);

        /// <param name="Event">The event or message that joins the two, null for a call.</param>
        /// <param name="At">Where the handler is connected, for an event.</param>
        /// <param name="How">How it is known or made when it is no plain call; null for one.</param>
        public sealed record Step(int Line, IReadOnlyList<Member> To, string? Event, Place? At, string? How)
        {
            /// <summary>The member is not called here: it is handed on or connected, and called by others.</summary>
            public bool Hands { get; set; }
        }

        /// <summary>Where a class is registered for an interface, as with dependency injection; null when nowhere.</summary>
        public Place? Registered(string service, string type)
        {
            if (_registered is null)
            {
                _registered = new Dictionary<(string, string), Place>();
                foreach (var file in _sources) foreach (var (s, c, line) in _index.Calls(file).Registered) _registered[(s, c)] = new Place(file, line, Around(file, line));
            }

            return _registered.TryGetValue((service, type), out var place) ? place : null;
        }

        /// <summary>The states a member sets: "Status = OrderStatus.Paid", for the values of an enum of the repository.</summary>
        public IEnumerable<string> StatesOf(Member member) => member.Parts
            .SelectMany(p => _index.Calls(p.File).States.Where(s => s.Line >= p.Entry.Line && s.Line <= p.Entry.EndLine))
            .Where(s => Types(s.Type).Any(t => t.Entry.Kind == "enum")).Select(s => $"{s.Name} = {s.Type}.{s.Value}").Distinct();

        public IReadOnlyList<(string File, SymbolIndex.Entry Entry)> Types(string name) => _types.TryGetValue(name, out var found) ? found : Array.Empty<(string, SymbolIndex.Entry)>();

        public Member? Find(string type, string name) => _members.TryGetValue((type, name), out var member) ? member : null;

        public IEnumerable<Member> Named(string name) => _byName.TryGetValue(name, out var found) ? found : Enumerable.Empty<Member>();

        public IReadOnlyList<Member> MembersOf(string type) => _byType.TryGetValue(type, out var members) ? members : Array.Empty<Member>();

        /// <summary>The classes that name the type after their colon, and those that name these.</summary>
        public IReadOnlyList<string> Derived(string type)
        {
            if (!_derived.ContainsKey(type)) return Array.Empty<string>();
            if (_allDerived.TryGetValue(type, out var known)) return known;
            var found = new List<string> { type };
            for (int i = 0; i < found.Count && found.Count < 50; i++)
            {
                if (_derived.TryGetValue(found[i], out var next)) found.AddRange(next.Where(n => !found.Contains(n)));
            }

            return _allDerived[type] = found.Skip(1).Where(_types.ContainsKey).ToList();
        }

        /// <summary>What a member calls and sends, in the order it is written.</summary>
        public List<Step> StepsOf(Member member)
        {
            var steps = new List<Step>();
            foreach (var (file, entry) in member.Parts)
            {
                foreach (var call in _index.Calls(file).Calls.Where(c => c.Line >= entry.Line && c.Line <= entry.EndLine))
                {
                    if (call.Name == ".ctor") continue;
                    var (targets, byName) = Targets(call.Type, call.Own, call.Name);
                    var to = targets.Where(t => t != member).ToList();
                    if (to.Count > 0) steps.Add(new Step(call.Line, to, null, null, byName ? "by its name only" : null));
                }

                foreach (var lookup in _index.Calls(file).Lookups.Where(l => l.Line >= entry.Line && l.Line <= entry.EndLine))
                {
                    var to = Found(lookup, member);
                    if (to.Count > 0) steps.Add(new Step(lookup.Line, to, null, null, How(lookup)));
                }

                foreach (var (attribute, line) in _index.Calls(file).Scans.Where(s => s.Line >= entry.Line && s.Line <= entry.EndLine))
                {
                    var to = Marked(attribute);
                    if (to.Count > 0) steps.Add(new Step(line, to, null, null, $"found by its attribute [{attribute}]"));
                }

                foreach (var handler in _index.Calls(file).Handlers.Where(h => h.Line >= entry.Line && h.Line <= entry.EndLine))
                {
                    var to = Targets(handler.Type, handler.Own, handler.Name).To.Where(m => m != member && m.Parts[0].Entry.Kind == "method").ToList();
                    if (to.Count > 0) steps.Add(new Step(handler.Line, to, null, null, handler.To is { } taken ? "handed to " + taken : "connected to " + handler.Event) { Hands = true });
                }

                foreach (var (name, with, owner, line) in _index.Calls(file).Sends.Select(s => (s.Type, s.With, (string?)null, s.Line)).Concat(_index.Calls(file).Raises.Select(r => (r.Event, "", (string?)r.Type, r.Line)))
                    .Where(s => s.Line >= entry.Line && s.Line <= entry.EndLine))
                {
                    // A method that is called on this very line with the new object is a plain call.
                    foreach (var (taker, at) in Takers(name, with, owner).Where(t => t.Taker != member && !steps.Any(s => s.Line == line && s.Event is null && s.To.Contains(t.Taker))).GroupBy(t => t.Taker).Select(g => g.First()).ToList())
                    {
                        steps.Add(new Step(line, new[] { taker }, name, at, null));
                    }
                }
            }

            // "bus.Publish(new OrderPlaced(id))": who takes it says more than that Publish is called.
            var sent = new HashSet<int>(steps.Where(s => s.Event is not null).Select(s => s.Line));
            return steps.Where(s => s.Event is not null || s.How is not null || !sent.Contains(s.Line) || !s.To.All(t => StepsInside(t) == 0)).OrderBy(s => s.Line).ToList();
        }

        /// <summary>The places that call a member, or hand it on as a handler; also through an interface or a base class.</summary>
        public IReadOnlyList<Place> CallersOf(Member member, CancellationToken cancellationToken)
        {
            if (_callers is null)
            {
                var all = new Dictionary<Member, List<Place>>();
                foreach (var file in _sources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var calls = _index.Calls(file);
                    foreach (var call in calls.Calls) AddTo(Targets(call.Type, call.Own, call.Name).To, file, call.Line);
                    foreach (var handler in calls.Handlers) AddTo(Targets(handler.Type, handler.Own, handler.Name).To, file, handler.Line, handler.To is { } taken ? "handed to " + taken : "connected to " + handler.Event);
                    foreach (var lookup in calls.Lookups) AddTo(Found(lookup, Around(file, lookup.Line)), file, lookup.Line, How(lookup));
                    foreach (var (attribute, line) in calls.Scans) AddTo(Marked(attribute), file, line, $"by its attribute [{attribute}]");
                }

                _callers = all;

                void AddTo(IEnumerable<Member> members, string file, int line, string? how = null)
                {
                    foreach (var called in members) List(all, called).Add(new Place(file, line, Around(file, line), how));
                }
            }

            return _callers.TryGetValue(member, out var places) ? places.Where(p => p.In != member).ToList() : Array.Empty<Place>();
        }

        /// <summary>Whether so many members call it that it says nothing about one of them: a log, a repository's Get.</summary>
        public bool IsUsual(Member member, CancellationToken cancellationToken) => CallersOf(member, cancellationToken).Select(p => p.In).Distinct().Skip(UsualCallers - 1).Any();

        /// <summary>The member a line is in.</summary>
        public Member? Around(string file, int line)
        {
            if (!_around.TryGetValue(file, out var members)) return null;
            (int First, int Last, Member In)? inner = null;
            foreach (var member in members) if (member.First <= line && member.Last >= line && (inner is null || member.First > inner.Value.First)) inner = member;
            return inner?.In;
        }

        /// <summary>
        /// The methods that are connected to an event: handed to a call with its type as argument (Subscribe&lt;T&gt;), or added to it.
        /// Where nothing is, the few methods with only this type as parameter, when it is handed to something that sends.
        /// </summary>
        /// <param name="with">The method the object is handed to.</param>
        /// <param name="owner">The type that calls its own event of this name; null for an object that is sent.</param>
        List<(Member Taker, Place At)> Takers(string name, string with, string? owner)
        {
            if (_takers is null)
            {
                _takers = new Dictionary<string, List<(Member, Place, string?)>>(StringComparer.Ordinal);
                foreach (var file in _sources)
                {
                    foreach (var handler in _index.Calls(file).Handlers.Where(h => h.Event is not null))
                    {
                        foreach (var taker in Targets(handler.Type, handler.Own, handler.Name).To.Where(m => m.Parts[0].Entry.Kind == "method"))
                        {
                            List(_takers, handler.Event!).Add((taker, new Place(file, handler.Line, Around(file, handler.Line)), handler.Owner));
                        }
                    }
                }
            }

            if (_takers.TryGetValue(name, out var connected))
            {
                // Many classes have an event "Changed": the one of this class, and those where the file does not say whose it is.
                bool Same(string? of) => owner is null || of is null || of == owner || Derived(owner).Contains(of) || Derived(of).Contains(owner);
                return connected.Where(c => Same(c.Owner)).Select(c => (c.Taker, c.At)).ToList();
            }

            if (owner is not null || !SendsWith.IsMatch(with) || !_types.TryGetValue(name, out var declared) || declared.Count != 1) return new List<(Member, Place)>();
            var takes = new Regex(@"\(\s*(?:in\s+)?(?:\w+\.)*" + Regex.Escape(name) + @"\s+\w+\s*(?:,\s*CancellationToken\b[^,)]*)?\)", RegexOptions.CultureInvariant);
            var found = _members.Values.Where(m => m.Name != ".ctor" && m.Parts.Any(p => p.Entry.Kind == "method" && takes.IsMatch(p.Entry.Signature)))
                .Select(m => (m, new Place(m.File, m.Line, m))).ToList();
            return found.Count > MaxTakers ? new List<(Member, Place)>() : found;
        }

        /// <summary>The calls in a member that lead to code of the repository.</summary>
        int StepsInside(Member member) => member.Parts.Sum(p => _index.Calls(p.File).Calls.Count(c => c.Line >= p.Entry.Line && c.Line <= p.Entry.EndLine && c.Name != ".ctor" && Targets(c.Type, c.Own, c.Name).To.Any(t => t != member)));

        static string How(CodeCalls.Lookup lookup) => $"found by its name with {lookup.With}";

        /// <summary>
        /// The methods a lookup by name can mean: of the type it is made on, else of the class around it, else the ones of the whole
        /// name anywhere. Of a name that is put together, all methods that begin and end like it.
        /// </summary>
        List<Member> Found(CodeCalls.Lookup lookup, Member? around)
        {
            bool Fits(Member m) => m != around && m.Parts[0].Entry.Kind == "method" && (lookup.Whole ? m.Name == lookup.Start
                : m.Name.Length > lookup.Start.Length + lookup.End.Length && m.Name.StartsWith(lookup.Start, StringComparison.Ordinal) && m.Name.EndsWith(lookup.End, StringComparison.Ordinal));

            var type = Resolve(lookup.Type, out _);
            var inside = type is null ? new List<string>() : new[] { type }.Concat(Derived(type)).ToList();
            var found = inside.SelectMany(MembersOf).Where(Fits).ToList();
            if (found.Count == 0 && around is not null) found = MembersOf(around.Type).Where(Fits).ToList();
            if (found.Count == 0 && lookup.Whole) found = Named(lookup.Start).Where(Fits).ToList();
            return found.Count > MaxFound ? new List<Member>() : found;
        }

        List<Member> Marked(string attribute)
        {
            if (_marked is null)
            {
                _marked = new Dictionary<string, List<Member>>(StringComparer.Ordinal);
                foreach (var (name, type, method) in _sources.SelectMany(f => _index.Calls(f).Marked))
                {
                    if (Find(type, method) is { } member && !List(_marked, name).Contains(member)) List(_marked, name).Add(member);
                }
            }

            return _marked.TryGetValue(attribute, out var found) ? found : new List<Member>();
        }

        (IReadOnlyList<Member> To, bool ByName) Targets(string? type, bool own, string name) =>
            _targets.TryGetValue((type, own, name), out var known) ? known : _targets[(type, own, name)] = FindTargets(type, own, name);

        (IReadOnlyList<Member> To, bool ByName) FindTargets(string? type, bool own, string name)
        {
            var found = new List<Member>();
            type = Resolve(type, out var foreign);
            if (foreign) return (found, false);
            if (type is null)
            {
                // Only one type has it, so it is most likely this one; said so in what is shown. Not "Where" or "Any": they are of a library.
                var named = CodeCalls.Usual.Contains(name) ? new List<Member>() : Named(name).Where(m => m.Name != ".ctor").ToList();
                if (named.Count == 1 && _types.ContainsKey(named[0].Type)) found.Add(named[0]);
                return (found, true);
            }

            var level = new List<string> { type };
            for (int i = 0; i < level.Count && level.Count < MaxBases && found.Count == 0; i++)
            {
                if (Find(level[i], name) is { } member) found.Add(member);
                else if (_bases.TryGetValue(level[i], out var up)) level.AddRange(up.Where(b => !level.Contains(b)));
            }

            // An interface or base class says what is called, the classes behind it what happens.
            if (name != ".ctor") found.AddRange(Derived(type).Select(d => Find(d, name)).Where(m => m is not null && !found.Contains(m)).Select(m => m!));
            if (found.Count == 0 && !own) found.AddRange(Named(name).Where(m => m.Parts.Any(p => p.Entry.Signature.Contains("(this "))).Take(1));
            return (found, false);
        }

        /// <summary>
        /// The type of the repository that is meant: "Selector.For" is what this method gives back. Null when it is not known;
        /// <paramref name="foreign"/> when it is one of a library.
        /// </summary>
        string? Resolve(string? type, out bool foreign)
        {
            foreign = false;
            if (type is null) return null;
            var parts = type.Split('.');
            var current = parts[0];
            foreign = !_types.ContainsKey(current);
            for (int i = 1; i < parts.Length && !foreign; i++)
            {
                var level = new List<string> { current };
                Member? member = null;
                for (int l = 0; l < level.Count && level.Count < MaxBases && member is null; l++)
                {
                    member = Find(level[l], parts[i]);
                    if (member is null && _bases.TryGetValue(level[l], out var up)) level.AddRange(up.Where(b => !level.Contains(b)));
                }

                if (member is null || ResultOf(member) is not { } result || !_types.ContainsKey(result)) return null;
                current = result;
            }

            return foreign ? null : current;
        }

        static readonly Regex Wrapped = new(@"^(?:[\w.]+\.)?(?:Task|ValueTask|Lazy)<(?<of>.+)>$", RegexOptions.CultureInvariant);

        /// <summary>The type a method gives back or a property has, by its simple name: "IGateway" for "public Task&lt;IGateway&gt; For(Order order)".</summary>
        string? ResultOf(Member member) => _results.TryGetValue(member, out var known) ? known : _results[member] = ReadResult(member);

        static string? ReadResult(Member member)
        {
            var signature = member.Parts[0].Entry.Signature;
            var match = Regex.Match(signature, @"(?<type>[\w.]+(?:<[^()]*>)?\??)\s+" + Regex.Escape(member.Name) + @"\s*(?:<[^()]*>\s*)?(?:\(|$)", RegexOptions.CultureInvariant);
            if (!match.Success) return null;
            var type = match.Groups["type"].Value.TrimEnd('?');
            if (Wrapped.Match(type) is { Success: true } wrapped) type = wrapped.Groups["of"].Value.Trim().TrimEnd('?');
            int generic = type.IndexOf('<');
            return Last(generic < 0 ? type : type.Substring(0, generic));
        }

        /// <summary>Whether a member has a body to look into: not one of an interface, and not abstract.</summary>
        public bool HasBody(Member member) => member.Parts.Any(p => !p.Entry.Signature.Contains("abstract ")) && !Types(member.Type).All(t => t.Entry.Kind == "interface");

        static string Last(string container) => container.Substring(container.LastIndexOf('.') + 1);

        static List<TValue> List<TKey, TValue>(Dictionary<TKey, List<TValue>> map, TKey key) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<TValue>();
            return list;
        }

        static HashSet<string> Set(Dictionary<string, HashSet<string>> map, string key)
        {
            if (!map.TryGetValue(key, out var set)) map[key] = set = new HashSet<string>(StringComparer.Ordinal);
            return set;
        }
    }
}
