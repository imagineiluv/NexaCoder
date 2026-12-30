using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Files;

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
        readonly HashSet<string> _screens;
        readonly Dictionary<string, IReadOnlyList<Member>> _opens = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<(string File, SymbolIndex.Entry Entry)>> _types = new(StringComparer.Ordinal);
        readonly Dictionary<(string Type, string Name), Member> _members = new();
        readonly Dictionary<string, List<Member>> _byName = new(StringComparer.Ordinal);
        readonly Dictionary<string, HashSet<string>> _bases = new(StringComparer.Ordinal);
        readonly Dictionary<string, HashSet<string>> _derived = new(StringComparer.Ordinal);
        readonly Dictionary<(string Type, string Name), string?> _fields = new(); // null: two classes of this name do not agree
        readonly Dictionary<(string Type, string Name), string> _texts = new();

        // Asked again and again for the callers of a whole repository.
        readonly Dictionary<string, List<Member>> _byType = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<(int First, int Last, Member In)>> _around = new(StringComparer.Ordinal);
        readonly Dictionary<string, IReadOnlyList<string>> _allDerived = new(StringComparer.Ordinal);
        readonly Dictionary<(string? Type, bool Own, string Name), (IReadOnlyList<Member> To, bool ByName)> _targets = new();
        readonly Dictionary<Member, string?> _results = new();
        readonly Dictionary<Member, List<Step>> _steps = new();
        Dictionary<Member, List<Place>>? _callers;
        Dictionary<string, List<(Member Taker, Place At, string? Owner)>>? _takers;
        Dictionary<(string Service, string Class), Place>? _registered;
        Dictionary<string, List<Member>>? _marked;
        Dictionary<string, List<(int Line, Member To, Member Through)>>? _given;
        Dictionary<Member, List<Member>>? _through;

        /// <param name="index">Refreshed for <paramref name="sources"/>.</param>
        /// <param name="sources">The files to look in: those that may be read, without generated ones and tests.</param>
        /// <param name="screens">What designers write (.Designer.cs, also indexed, and .xaml): only the handlers count that they connect.</param>
        public CallGraph(SymbolIndex index, IReadOnlyList<string> sources, CancellationToken cancellationToken, IEnumerable<string>? screens = null)
        {
            _index = index;
            _sources = sources;
            _screens = new HashSet<string>(screens ?? Enumerable.Empty<string>(), PathUtil.Comparer);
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

                var calls = index.Calls(file);
                foreach (var (type, @base) in calls.Bases)
                {
                    Set(_bases, type).Add(@base);
                    Set(_derived, @base).Add(type);
                }

                foreach (var (type, name, of) in calls.Fields) _fields[(type, name)] = _fields.TryGetValue((type, name), out var before) && before != of ? null : of;
                foreach (var (type, name, value) in calls.Texts) _texts[(type, name)] = value;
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
        public sealed record Place(string File, int Line, Member? In, string? How = null)
        {
            /// <summary>By a name that is written nowhere as a whole.</summary>
            public bool PutTogether { get; set; }

            /// <summary>The event it is connected to here, and the type that has the event when that is known.</summary>
            public (string Name, string? Owner)? Event { get; set; }
        }

        /// <param name="Event">The event or message that joins the two, null for a call.</param>
        /// <param name="At">Where the handler is connected, for an event.</param>
        /// <param name="How">How it is known or made when it is no plain call; null for one.</param>
        public sealed record Step(int Line, IReadOnlyList<Member> To, string? Event, Place? At, string? How)
        {
            /// <summary>The member is not called here: it is handed on or connected, and called by others.</summary>
            public bool Hands { get; set; }

            /// <summary>One of these is called, and which one only the callers know: each of them shows its own.</summary>
            public bool ByCallers { get; set; }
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

        public IReadOnlyList<string> Sources => _sources;

        /// <summary>Designer files and XAML, which only connect events.</summary>
        public IReadOnlyCollection<string> Screens => _screens;

        /// <summary>What a type derives from, near and far.</summary>
        public IEnumerable<string> BasesOf(string type) => UpFrom(type).Skip(1);

        /// <summary>It derives from a class or an interface of a library, which may call what the code itself never does.</summary>
        public bool HasForeignBase(string type) => UpFrom(type).Any(t => _bases.TryGetValue(t, out var up) && up.Any(b => !_types.ContainsKey(b)));

        /// <summary>Somewhere a method is found by a name that only the running program knows: GetMethod(tag.Name).</summary>
        public bool FindsUnknownNames => _findsUnknown ??= _sources.Any(f => _index.Calls(f).Lookups.Any(l => !l.Whole && l.Start.Length + l.End.Length < 2));

        bool? _findsUnknown;

        public IEnumerable<Member> Methods => _members.Values.Where(m => m.Parts[0].Entry.Kind == "method");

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

        /// <summary>Of what one call can lead to, the class that others derive from first: what is there holds for most of them.</summary>
        public IEnumerable<Member> BaseFirst(IReadOnlyList<Member> targets) => targets.Count < 2 ? targets : targets.OrderByDescending(t => Derived(t.Type).Count);

        /// <summary>What a member calls and sends, in the order it is written.</summary>
        public IReadOnlyList<Step> StepsOf(Member member) => _steps.TryGetValue(member, out var known) ? known : _steps[member] = FindSteps(member);

        /// <summary>How many members run because of this one, as far as it matters for telling a large part of a program from a small one.</summary>
        public int Reach(Member member, int max = 200)
        {
            var seen = new HashSet<Member> { member };
            var next = new Queue<Member>(seen);
            while (next.Count > 0 && seen.Count < max) foreach (var to in StepsOf(next.Dequeue()).SelectMany(s => s.To)) if (seen.Add(to)) next.Enqueue(to);
            return seen.Count - 1;
        }

        List<Step> FindSteps(Member member)
        {
            var steps = new List<Step>();
            foreach (var (file, entry) in member.Parts)
            {
                foreach (var call in _index.Calls(file).Calls.Where(c => c.Line >= entry.Line && c.Line <= entry.EndLine))
                {
                    if (call.Name == ".ctor")
                    {
                        var opened = call.Type is { } made ? Opens(made).Where(t => t != member).ToList() : new List<Member>();
                        foreach (var one in opened) steps.Add(new Step(call.Line, new[] { one }, null, null, one.Name == ".ctor" ? "a screen" : "runs when it opens"));
                        continue;
                    }

                    var (targets, byName) = Targets(call.Type, call.Own, call.Name);
                    var to = targets.Where(t => t != member).ToList();
                    if (to.Count > 0) steps.Add(new Step(call.Line, to, null, null, byName ? "by its name only" : null));
                }

                foreach (var lookup in _index.Calls(file).Lookups.Where(l => l.Line >= entry.Line && l.Line <= entry.EndLine))
                {
                    var to = Found(lookup, member);
                    if (to.Count > 0) steps.Add(new Step(lookup.Line, to, null, null, How(lookup)));
                    else if (lookup.Parts is not null && Through(member) is { Count: > 0 } any) steps.Add(new Step(lookup.Line, any, null, null, $"found by the name its callers give, with {lookup.With}") { ByCallers = true });
                }

                foreach (var group in GivenIn(file).Where(g => g.Line >= entry.Line && g.Line <= entry.EndLine && g.To != member).GroupBy(g => (g.Line, g.Through)))
                {
                    steps.Add(new Step(group.Key.Line, group.Select(g => g.To).Distinct().ToList(), null, null, $"found by its name through {group.Key.Through}"));
                }

                foreach (var (attribute, line) in _index.Calls(file).Scans.Where(s => s.Line >= entry.Line && s.Line <= entry.EndLine))
                {
                    var to = Marked(attribute);
                    if (to.Count > 0) steps.Add(new Step(line, to, null, null, $"found by its attribute [{attribute}]"));
                }

                foreach (var handler in _index.Calls(file).Handlers.Where(h => h.Line >= entry.Line && h.Line <= entry.EndLine))
                {
                    var to = Handles(handler).Where(m => m != member).ToList();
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
            // What a lambda does that is connected to an event is not done here.
            steps.RemoveAll(s => s.Event is null && s.How is null && steps.Any(h => h.Hands && h.Line == s.Line && s.To.All(h.To.Contains)));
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
                    foreach (var handler in calls.Handlers) AddTo(Handles(handler), file, handler.Line, handler.To is { } taken ? "handed to " + taken : "connected to " + handler.Event, false,
                        handler.To is null && handler.Event is { } name ? (name, OwnerOf(handler.Owner)) : null);
                    foreach (var made in calls.Calls.Where(c => c.Name == ".ctor" && c.Type is not null)) AddTo(Opens(made.Type!).Where(m => m.Name != ".ctor"), file, made.Line, "by opening it");
                    foreach (var lookup in calls.Lookups) AddTo(Found(lookup, Around(file, lookup.Line)), file, lookup.Line, How(lookup), !lookup.Whole);
                    foreach (var (attribute, line) in calls.Scans) AddTo(Marked(attribute), file, line, $"by its attribute [{attribute}]");
                    foreach (var (line, to, through) in GivenIn(file)) AddTo(new[] { to }, file, line, $"by its name through {through}", true);
                }

                foreach (var file in _screens) foreach (var handler in _index.Calls(file).Handlers) AddTo(Handles(handler), file, handler.Line, "connected to " + handler.Event);
                _callers = all;

                void AddTo(IEnumerable<Member> members, string file, int line, string? how = null, bool putTogether = false, (string, string?)? connected = null)
                {
                    foreach (var called in members) List(all, called).Add(new Place(file, line, Around(file, line), how) { PutTogether = putTogether, Event = connected });
                }
            }

            return _callers.TryGetValue(member, out var places) ? places.Where(p => p.In != member).ToList() : Array.Empty<Place>();
        }

        // What Windows Forms, WPF and services call by themselves once an object is made and shown or started.
        static readonly string[] Overrides = { "OnStartup", "OnStart", "OnInitialized", "OnSourceInitialized", "OnHandleCreated", "OnLoad", "OnShown", "OnContentRendered" };
        static readonly HashSet<string> Openings = new(StringComparer.Ordinal) { "Startup", "Initialized", "SourceInitialized", "HandleCreated", "Load", "Loaded", "Shown", "ContentRendered" };
        static readonly Regex XamlOpening = new(@"\b(?:" + string.Join("|", Openings) + @")\s*=\s*""(?<name>\w+)""", RegexOptions.CultureInvariant);

        /// <summary>
        /// What runs of a screen, an application or a service when it is made and shown: its constructor, the overrides the framework
        /// calls, and the handlers of its Load event, which often only the designer's file names. Empty for other classes.
        /// </summary>
        public IReadOnlyList<Member> Opens(string type)
        {
            if (_opens.TryGetValue(type, out var known)) return known;
            _opens[type] = Array.Empty<Member>();
            var found = new List<Member>();
            foreach (var name in Overrides)
            {
                var own = UpFrom(type).Select(t => Find(t, name)).FirstOrDefault(m => m is not null && m.Parts.Any(p => p.Entry.Signature.Contains("override ")));
                if (own is not null) found.Add(own);
            }

            foreach (var file in Types(type).Select(t => t.File).Distinct())
            {
                var designer = file.Substring(0, file.Length - 3) + ".Designer.cs";
                if (_screens.Contains(designer))
                {
                    foreach (var handler in _index.Calls(designer).Handlers.Where(h => h.Event is not null && Openings.Contains(h.Event) && h.Owner == type)) found.AddRange(Handles(handler).Where(m => !found.Contains(m)));
                }

                var view = file.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase) ? file.Substring(0, file.Length - 3) : null;
                if (view is null || !_screens.Contains(view)) continue;
                var text = TextFile.Read(view).Text;
                int end = Regex.Match(text, @"<[\w:.]+[^>]*>", RegexOptions.CultureInvariant) is { Success: true } first ? first.Index + first.Length : 0; // the window itself, not a control in it
                foreach (Match opening in XamlOpening.Matches(text.Substring(0, end))) if (Find(type, opening.Groups["name"].Value) is { } handler && !found.Contains(handler)) found.Add(handler);
            }

            if (found.Count > 0 && Find(type, ".ctor") is { } made) found.Insert(0, made);
            return _opens[type] = found;
        }

        /// <summary>A member as one file has it: "Program.Main" of two programs are two.</summary>
        public Member? In(string file, string name)
        {
            foreach (var entry in _index.Entries(file).Where(e => e.Name == name && e.Kind == "method"))
            {
                var type = Last(entry.Container);
                if (Find(type, name) is not { } whole) continue;
                if (whole.Parts.All(p => p.File == file)) return whole;
                var own = new Member(type, name);
                own.Parts.Add((file, entry));
                return own;
            }

            return null;
        }

        /// <summary>Where the event is raised that a method is connected to: what comes before the method when the program runs.</summary>
        public IEnumerable<Place> RaisersOf((string Name, string? Owner) connected) => _sources
            .SelectMany(f => _index.Calls(f).Raises.Where(r => r.Event == connected.Name && (connected.Owner is null || r.Type == connected.Owner || Derived(connected.Owner).Contains(r.Type) || Derived(r.Type).Contains(connected.Owner)))
                .Select(r => new Place(f, r.Line, Around(f, r.Line))
                {
                    Event = _index.Calls(f).Relays.Where(x => x.Line == r.Line && x.Event == r.Event).Select(x => ((string, string?)?)(x.From, OwnerOf(x.Owner))).FirstOrDefault(),
                })).Where(p => p.In is not null);

        /// <summary>The members that a file connects to events of other classes.</summary>
        public IEnumerable<(Member To, string Event)> Connected(string file) => _index.Calls(file).Handlers.Where(h => h.Event is not null && h.To is null)
            .SelectMany(h => Handles(h).Where(m => OwnerOf(h.Owner) != m.Type).Select(m => (m, h.Event!)));

        /// <summary>A window or a part of one: it has a designer file or a view, or runs something when it opens.</summary>
        public bool IsScreen(string type) => Opens(type).Count > 0 || Types(type).Any(t => _screens.Contains(t.File.Substring(0, t.File.Length - 3) + ".Designer.cs") || (t.File.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase) && _screens.Contains(t.File.Substring(0, t.File.Length - 3))));

        /// <summary>Whether so many members call it that it says nothing about one of them: a log, a repository's Get.</summary>
        public bool IsUsual(Member member, CancellationToken cancellationToken) => CallersOf(member, cancellationToken).Select(p => p.In).Distinct().Skip(UsualCallers - 1).Any();

        /// <summary>Gives the one object of its own class: Shop.Instance, Shop.GetInstance().</summary>
        public bool IsSingleton(Member member) => member.Parts[0].Entry.Kind is "method" or "property" && member.Parts[0].Entry.Signature.Contains("static ") && ResultOf(member) == member.Type &&
            Regex.IsMatch(member.Name, "Instance|^(?:Current|Default|Me|This|Self)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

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
                        foreach (var taker in Handles(handler))
                        {
                            List(_takers, handler.Event!).Add((taker, new Place(file, handler.Line, Around(file, handler.Line)), OwnerOf(handler.Owner)));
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

            if (lookup.Start.Length + lookup.End.Length < 2) return new List<Member>(); // only the callers know the name
            var type = Resolve(lookup.Type, out _);
            var inside = type is null ? new List<string>() : new[] { type }.Concat(Derived(type)).ToList();
            var found = inside.SelectMany(MembersOf).Where(Fits).ToList();
            if (found.Count == 0 && around is not null) found = MembersOf(around.Type).Where(Fits).ToList();
            if (found.Count == 0 && lookup.Whole) found = Named(lookup.Start).Where(Fits).ToList();
            return found.Count > MaxFound ? new List<Member>() : found;
        }

        /// <summary>
        /// Calls of a method that looks up the name it is given, by file: Run("PLC", Tags.LOAD) where Run does GetMethod(kind + "_" + name)
        /// calls PLC_LOAD. The compiler sees neither end of it, and a search for the method's name finds nothing.
        /// </summary>
        IReadOnlyList<(int Line, Member To, Member Through)> GivenIn(string file)
        {
            if (_given is null)
            {
                _given = new Dictionary<string, List<(int, Member, Member)>>(StringComparer.Ordinal);
                _through = new Dictionary<Member, List<Member>>();
                var lookups = new Dictionary<Member, List<CodeCalls.Lookup>>();
                foreach (var source in _sources)
                {
                    foreach (var lookup in _index.Calls(source).Lookups.Where(l => l.Parts is not null)) if (Around(source, lookup.Line) is { } around) List(lookups, around).Add(lookup);
                }

                var names = new HashSet<string>(lookups.Keys.Select(m => m.Name), StringComparer.Ordinal);
                if (names.Count > 0)
                {
                    foreach (var source in _sources)
                    {
                        var calls = _index.Calls(source);
                        foreach (var given in calls.GivenNames.Where(g => names.Contains(g.Name)))
                        {
                            var called = calls.Calls.Where(c => c.Line == given.Line && c.Name == given.Name).SelectMany(c => Targets(c.Type, c.Own, c.Name).To).FirstOrDefault(lookups.ContainsKey);
                            if (called is null) continue;
                            foreach (var lookup in lookups[called])
                            {
                                foreach (var to in Found(Filled(lookup, given.Arguments), called))
                                {
                                    List(_given, source).Add((given.Line, to, called));
                                    if (!List(_through, called).Contains(to)) List(_through, called).Add(to);
                                }
                            }
                        }
                    }
                }
            }

            return _given.TryGetValue(file, out var found) ? found : Array.Empty<(int, Member, Member)>();
        }

        /// <summary>The methods that a method which looks up a name is given by its callers.</summary>
        IReadOnlyList<Member> Through(Member member)
        {
            GivenIn("");
            return _through!.TryGetValue(member, out var found) ? found : Array.Empty<Member>();
        }

        /// <summary>The lookup with what one caller gives for its parameters.</summary>
        CodeCalls.Lookup Filled(CodeCalls.Lookup lookup, IReadOnlyList<string?> arguments)
        {
            var start = new System.Text.StringBuilder();
            var end = new System.Text.StringBuilder();
            bool open = false;
            foreach (var part in lookup.Parts!)
            {
                var text = part[0] == '#' ? int.TryParse(part.Substring(1), out var at) && at < arguments.Count ? TextOf(arguments[at]) : null : TextOf(part);
                if (text is null)
                {
                    open = true;
                    end.Clear();
                }
                else
                {
                    (open ? end : start).Append(text);
                }
            }

            // Of "PLC_" and an unknown rest any method could be meant.
            bool whole = !open;
            return start.Length + end.Length < 3 ? lookup with { Start = "\0", End = "", Whole = true } : lookup with { Start = start.ToString(), End = end.ToString(), Whole = whole };
        }

        /// <summary>The text of a constant, of a field with a text, or of an enum value; null when it is not known.</summary>
        string? TextOf(string? value)
        {
            if (value is null || value == "*") return null;
            if (value[0] == '=') return value.Substring(1);
            int dot = value.IndexOf('.');
            string type = value.Substring(0, dot).TrimStart(CodeCalls.Elsewhere), name = value.Substring(dot + 1);
            if (value[0] != CodeCalls.Elsewhere && Types(type).Any(t => t.Entry.Kind == "enum")) return name;
            return UpFrom(type).Select(t => _texts.TryGetValue((t, name), out var text) ? text : null).FirstOrDefault(t => t is not null);
        }

        /// <summary>A type and what it derives from, nearest first.</summary>
        IEnumerable<string> UpFrom(string type)
        {
            var level = new List<string> { type };
            for (int i = 0; i < level.Count && i < MaxBases; i++)
            {
                yield return level[i];
                if (_bases.TryGetValue(level[i], out var up)) level.AddRange(up.Where(b => !level.Contains(b)));
            }
        }

        /// <summary>The methods that are handed on. Where the type of what they are taken from is not known, it is more likely a value than a method.</summary>
        IEnumerable<Member> Handles(CodeCalls.Handler handler) => handler.Type is { Length: > 0 } type && type[0] == CodeCalls.Elsewhere && Resolve(type, out _) is null
            ? Enumerable.Empty<Member>() : Targets(handler.Type, handler.Own, handler.Name).To.Where(m => m.Parts[0].Entry.Kind == "method");

        /// <summary>The type an event belongs to; null when it is not known, "" for one of a library.</summary>
        string? OwnerOf(string? type) => type is not { Length: > 0 } || type[0] != CodeCalls.Elsewhere ? type : Resolve(type, out var foreign) ?? (foreign ? "" : null);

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
            if (type is not null && name.StartsWith(CodeCalls.OfBase, StringComparison.Ordinal))
            {
                // base.Load(): the one above, never the class itself or one that derives from it.
                var above = UpFrom(type).Skip(1).Select(t => Find(t, name.Substring(CodeCalls.OfBase.Length))).FirstOrDefault(m => m is not null);
                if (above is not null) found.Add(above);
                return (found, false);
            }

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
            int next = 1;
            if (current.Length > 0 && current[0] == CodeCalls.Elsewhere)
            {
                // A member that another part of the class or a base class declares; else a static class, perhaps with its namespace.
                var name = parts[1];
                next = 2;
                if (IsField(current.Substring(1), name, out var of))
                {
                    if (of is null) return null;
                    current = of;
                }
                else if (Find(current.Substring(1), name) is not null || !char.IsUpper(name[0]))
                {
                    return null;
                }
                else
                {
                    current = name;
                    for (int i = next; i < parts.Length && !_types.ContainsKey(current); i++)
                    {
                        if (Types(parts[i]).Any(t => InNamespace(t.Entry.Container, parts, i))) (current, next) = (parts[i], i + 1);
                    }
                }
            }

            foreign = !_types.ContainsKey(current);
            for (int i = next; i < parts.Length && !foreign; i++)
            {
                if (IsField(current, parts[i], out var of))
                {
                    if (of is null) return null;
                    current = of;
                    foreign = !_types.ContainsKey(current);
                    continue;
                }

                var member = UpFrom(current).Select(t => Find(t, parts[i])).FirstOrDefault(m => m is not null);
                if (member is null || ResultOf(member) is not { } result || !_types.ContainsKey(result)) return null;
                current = result;
            }

            return foreign ? null : current;

            // parts[1..at] is the end of the namespace.
            static bool InNamespace(string container, string[] parts, int at)
            {
                var written = string.Join(".", parts, 1, at - 1);
                return container == written || container.EndsWith("." + written, StringComparison.Ordinal);
            }
        }

        /// <summary>Whether a type or one of its bases has a field or property of this name, in any of its files; <paramref name="of"/> is its type, null when not known.</summary>
        bool IsField(string type, string name, out string? of)
        {
            foreach (var t in UpFrom(type)) if (_fields.TryGetValue((t, name), out of)) return true;
            of = null;
            return false;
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
