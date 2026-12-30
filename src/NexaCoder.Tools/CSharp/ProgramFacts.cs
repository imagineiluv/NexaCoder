using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What holds a program together beside its projects: the class where the events come together, the objects there is only one of,
    /// the places that choose a class when the program runs, projects that are of one kind, the files it reads its settings from, and
    /// what is no part of it. None of it is in a project file, and each lies in one line somewhere.
    /// </summary>
    internal sealed class ProgramFacts
    {
        const int MinChoice = 3;   // classes of one kind that a method makes, to be a choice between them
        const int MinUsers = 3;    // files that use the one object of a class
        const int MinEvents = 3;   // events of the program that one class takes in
        const int MinProjects = 3; // projects with a class for the same interface or base class
        const int MaxLooked = 60;

        static readonly Regex OneName = new(@"^_?(?:Instance|Current|Default|Me|Self|[a-z]?[Ii]nstance|Inst)$", RegexOptions.CultureInvariant);
        static readonly Regex Logs = new(@"^(?:N?Log|Logger|Logging|LogManager|Trace|Tracer|Debug)\w*$|Logger$", RegexOptions.CultureInvariant);
        static readonly Regex ByName = new(@"\b(?:Activator\s*\.\s*CreateInstance|Assembly\s*\.\s*Load(?:From|File)?)\s*\(", RegexOptions.CultureInvariant);
        static readonly Regex FileName = new(@"""(?<name>[^""\r\n*?<>|]*[\w)\]}-]\.(?<kind>json|xml|ini|config|ya?ml|cfg|conf|properties|txt|csv|db|sqlite))""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex Reads = new(@"Load|Read|Open|Config|Setting|Init|Parse|Import", RegexOptions.CultureInvariant);
        static readonly Regex Sure = new("^(?:json|xml|ini|config|ya?ml|cfg|conf|properties)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        readonly CallGraph _graph;
        readonly SymbolIndex _index;
        readonly Func<string, string> _read;
        readonly Func<string, string> _display;
        readonly Func<string, string, string?> _project;
        readonly HashSet<string> _named = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="read">The text of a file.</param>
        /// <param name="project">The name of the project of a file when the class is one of its main classes, else null.</param>
        public ProgramFacts(CallGraph graph, SymbolIndex index, Func<string, string> read, Func<string, string> display, Func<string, string, string?> project)
        {
            _graph = graph;
            _index = index;
            _read = read;
            _display = display;
            _project = project;
        }

        /// <summary>What an answer has to say about this kind of fact, for the model.</summary>
        internal const string Hub = "where the events come together", One = "the objects there is only one of", Choice = "where the class is chosen when the program runs", Kind = "which projects are of one kind",
            Setting = "which files the settings come from", LeftOut = "what lies in the folders but is no part of the program";

        /// <summary>The facts, each a line of a list; what does not fit is left out.</summary>
        /// <param name="leftOut">The files that no project compiles, in words, or null.</param>
        public List<ProgramFact> Find(int maxTokens, string? leftOut, CancellationToken cancellationToken)
        {
            int most = maxTokens < 700 ? 4 : 6;
            var facts = new List<ProgramFact>();
            foreach (var fact in Hubs(cancellationToken).Concat(Ones(cancellationToken)).Concat(Choices(cancellationToken)).Concat(Kinds()).Concat(Settings(most, cancellationToken))
                .Concat(leftOut is null ? Array.Empty<ProgramFact>() : new[] { new ProgramFact(LeftOut, "no part of the program, as no project compiles it: " + leftOut, Folders(leftOut).Concat(new[] { "컴파일", "빌드에", "빌드되", "빌드 대상", "not compiled", "no project compiles" })) }).Concat(Loads(cancellationToken)))
            {
                int cost = TokenEstimator.Estimate(fact.Line) + 2;
                if (cost > maxTokens) continue;
                maxTokens -= cost;
                facts.Add(fact);
            }

            return facts;
        }

        static IEnumerable<string> Folders(string places) => Regex.Matches(places, @"(?<name>[^/,]+)/ \(").Cast<Match>().Select(m => m.Groups["name"].Value);

        /// <summary>The class that takes in what the others report: most of what happens while the program runs begins there.</summary>
        IEnumerable<ProgramFact> Hubs(CancellationToken cancellationToken)
        {
            var events = new HashSet<string>(_graph.Sources.SelectMany(_index.Entries).Where(e => e.Kind == "event").Select(e => e.Name), StringComparer.Ordinal);
            var taken = new List<(CallGraph.Member To, string Event)>();
            foreach (var file in _graph.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                taken.AddRange(_graph.Connected(file).Where(c => events.Contains(c.Event)));
            }

            // A window takes events only to show them.
            foreach (var hub in taken.GroupBy(t => t.To.Type).Select(g => (Type: g.Key, By: g.GroupBy(t => t.Event).Select(e => e.First()).ToList())).Where(h => h.By.Count >= MinEvents && !_graph.IsScreen(h.Type))
                .OrderByDescending(h => h.By.Count).ThenBy(h => h.Type, StringComparer.Ordinal).Take(1))
            {
                var most = hub.By.OrderByDescending(t => t.To.Parts.Sum(p => p.Entry.EndLine - p.Entry.Line)).ToList(); // the long ones do something
                yield return new ProgramFact(Hub, $"the events of the other parts come together in {hub.Type}: {string.Join(", ", most.Take(4).Select(t => $"{t.To.Name} ({t.Event}, {At(t.To.File, t.To.Line)})"))}{(most.Count > 4 ? $" and {most.Count - 4} more" : "")}",
                    most.Take(4).Select(t => t.To.Name));
            }
        }

        /// <summary>Projects that each bring one class for the same interface: the drivers, the exporters.</summary>
        IEnumerable<ProgramFact> Kinds()
        {
            var made = _graph.Sources.SelectMany(f => _index.Entries(f).Where(e => e.Kind == "class").Select(e => (Project: _project(f, e.Name), e.Name))).Where(c => c.Project is not null).Distinct()
                .SelectMany(c => _graph.BasesOf(c.Name).Distinct().Where(b => _graph.Types(b).Count > 0).Select(b => (Base: b, c.Project, c.Name))).GroupBy(c => c.Base)
                .Select(g => (Base: g.Key, Projects: g.Select(c => c.Project!).Distinct().OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(), Classes: g.Count()))
                .Where(k => k.Projects.Count >= MinProjects && k.Classes <= k.Projects.Count * 2).OrderByDescending(k => k.Projects.Count).ThenBy(k => k.Classes).ToList();
            foreach (var kind in made.GroupBy(k => string.Join("|", k.Projects)).Select(g => g.First()).Take(1))
            {
                var at = _graph.Types(kind.Base)[0];
                yield return new ProgramFact(Kind, $"projects of one kind, each with a class for {kind.Base} ({At(at.File, at.Entry.Line)}): {string.Join(", ", kind.Projects.Take(6))}{(kind.Projects.Count > 6 ? $" and {kind.Projects.Count - 6} more" : "")}", new[] { kind.Base });
            }
        }

        /// <summary>The whole path once, then the name of the file.</summary>
        string At(string file, int line) => $"{(_named.Add(file) ? _display(file) : System.IO.Path.GetFileName(file))}:{line}";

        /// <summary>Classes of which there is one object that others take by its name: Store.Instance.</summary>
        IEnumerable<ProgramFact> Ones(CancellationToken cancellationToken)
        {
            var ones = _graph.Sources.SelectMany(f => _index.Entries(f).Where(e => e.Kind is "field" or "property" or "method" && e.Signature.Contains("static ") && !e.Signature.Contains("private ") &&
                    (OneName.IsMatch(e.Name) || e.Name is "GetInstance") && Regex.IsMatch(e.Signature, @"\b" + Regex.Escape(Last(e.Container)) + @"\b\s+\w+", RegexOptions.CultureInvariant)).Select(e => (File: f, Type: Last(e.Container), Entry: e)))
                .Where(o => !Logs.IsMatch(o.Type)).GroupBy(o => o.Type).Select(g => g.First()).Take(MaxLooked).ToList();
            if (ones.Count == 0) yield break;
            var users = ones.ToDictionary(o => o.Type, _ => 0, StringComparer.Ordinal);
            foreach (var file in _graph.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = _read(file);
                foreach (var one in ones) if (one.File != file && text.IndexOf(one.Type + "." + one.Entry.Name, StringComparison.Ordinal) >= 0) users[one.Type]++;
            }

            var most = ones.Where(o => users[o.Type] >= MinUsers).OrderByDescending(o => users[o.Type]).ToList();
            if (most.Count > 0) yield return new ProgramFact(One, $"only one object of each, used all over: {string.Join(", ", most.Take(4).Select(o => $"{o.Type} ({At(o.File, o.Entry.Line)}, by {users[o.Type]} files)"))}{(most.Count > 4 ? $" and {most.Count - 4} more" : "")}",
                new[] { "싱글", "단일 객체", "단일 인스턴스", "하나뿐", "하나만", "유일", "전역", "singleton", "single object", "single instance", "only one", "one object" });
        }

        /// <summary>A method that makes one of several classes of the same kind: by a switch, a chain of if, or a table.</summary>
        IEnumerable<ProgramFact> Choices(CancellationToken cancellationToken)
        {
            var found = new List<(CallGraph.Member In, string Base, List<string> Made)>();
            foreach (var file in _graph.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var made in _index.Calls(file).Calls.Where(c => c.Name == ".ctor" && c.Type is not null).Select(c => (In: _graph.Around(file, c.Line), Type: c.Type!)).Where(m => m.In is not null).GroupBy(m => m.In!))
                {
                    var types = made.Select(m => m.Type).Distinct().Where(t => _graph.Types(t).Count > 0).ToList();
                    if (types.Count < MinChoice) continue;
                    var kind = types.SelectMany(t => _graph.BasesOf(t).Select(b => (Base: b, Type: t))).Where(b => _graph.Types(b.Base).Count > 0 && !b.Base.EndsWith("Exception", StringComparison.Ordinal)).GroupBy(b => b.Base).Select(g => (g.Key, Types: g.Select(b => b.Type).Distinct().ToList()))
                        .Where(g => g.Types.Count >= MinChoice).OrderByDescending(g => g.Types.Count).ThenBy(g => _graph.Derived(g.Key).Count).FirstOrDefault();
                    if (kind.Key is not null && By(made.Key, kind.Types) is not null) found.Add((made.Key, kind.Key, kind.Types));
                }
            }

            // The one that chooses between the most, and what most of the program hangs on.
            // Which screen is shown says less than which part does the work.
            foreach (var (member, @base, made) in found.OrderBy(f => _graph.IsScreen(f.Base) || f.Made.Any(_graph.IsScreen)).ThenByDescending(f => f.Made.Count).GroupBy(f => f.Base).Select(g => g.First()).Take(2))
            {
                yield return new ProgramFact(Choice, $"chooses the class when the program runs: {member} ({At(member.File, member.Line)}) makes one of {made.Count} classes of {@base} ({string.Join(", ", made.Take(3))}{(made.Count > 3 ? ", ..." : "")}){By(member, made)}", new[] { member.ToString(), By(member, made)!.Replace(" by ", "").Trim('`') }.Where(t => t.Length > 5));
            }
        }

        /// <summary>" by `type`" for a switch, "" for a chain of conditions, null when nothing is chosen: all of them are made.</summary>
        string? By(CallGraph.Member member, List<string> made)
        {
            var (file, entry) = member.Parts[0];
            var code = CSharpStructure.Parse(string.Join("\n", _read(file).Split('\n').Skip(entry.Line - 1).Take(entry.EndLine - entry.Line + 1))).GetRoot();
            int Made(SyntaxNode node) => node.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Select(o => o.Type.ToString()).Distinct().Count(t => made.Contains(Last(t)));
            bool Makes(SyntaxNode node) => Made(node) >= MinChoice;
            var by = code.DescendantNodes().Select(n => n is SwitchStatementSyntax s && Makes(s) ? s.Expression : n is SwitchExpressionSyntax e && Makes(e) ? e.GoverningExpression : null).FirstOrDefault(n => n is not null);
            if (by is not null) return $" by `{Regex.Replace(by.ToString().Trim('(', ')'), @"\s+", " ")}`";

            // "if (a) list.Add(new A()); if (b) list.Add(new B());" can make all of them.
            return code.DescendantNodes().OfType<IfStatementSyntax>().Count(i => Made(i.Statement) > 0 &&
                (i.Else is not null || i.Parent is ElseClauseSyntax || i.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any())) >= MinChoice - 1 ? "" : null;
        }

        /// <summary>Files with settings whose names stand in the code.</summary>
        IEnumerable<ProgramFact> Settings(int most, CancellationToken cancellationToken)
        {
            var found = new List<(string Name, bool Sure, string File, int Line, CallGraph.Member? In)>();
            foreach (var file in _graph.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = _read(file);
                if (!FileName.IsMatch(text)) continue;
                var lines = text.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                    foreach (Match match in FileName.Matches(lines[i]))
                    {
                        var name = match.Groups["name"].Value.Replace(@"\\", @"\").Replace("{", "<").Replace("}", ">").TrimStart('\\', '/');
                        var around = _graph.Around(file, i + 1);
                        bool sure = Sure.IsMatch(match.Groups["kind"].Value);
                        if (name.Contains(' ') || (!sure && !Reads.IsMatch(lines[i]) && (around is null || !Reads.IsMatch(around.Name)))) continue;
                        found.Add((name, sure, file, i + 1, around));
                    }
                }
            }

            var files = found.GroupBy(f => f.Name.Substring(f.Name.LastIndexOfAny(new[] { '\\', '/' }) + 1), StringComparer.OrdinalIgnoreCase).Select(g => (First: g.OrderByDescending(f => f.In is not null && Reads.IsMatch(f.In.Name)).ThenByDescending(f => f.Name.Length).First(), Count: g.Count()))
                .OrderByDescending(f => f.First.Sure).ThenByDescending(f => f.First.In is not null && Reads.IsMatch(f.First.In.Name)).ThenByDescending(f => f.Count).ToList();
            if (files.Count > 0) yield return new ProgramFact(Setting, $"files it reads settings or data from: {string.Join(", ", files.Take(most).Select(f => $"{f.First.Name} ({(f.First.In is null ? "" : f.First.In + ", ")}{At(f.First.File, f.First.Line)})"))}{(files.Count > most ? $" and {files.Count - most} more" : "")}", files.Take(most).Select(f => f.First.Name.Substring(f.First.Name.LastIndexOfAny(new[] { '\\', '/' }) + 1)));
        }

        /// <summary>Classes that come from a name or a file: no reference in the code leads to them.</summary>
        IEnumerable<ProgramFact> Loads(CancellationToken cancellationToken)
        {
            var found = new List<(CallGraph.Member In, string File, int Line)>();
            foreach (var file in _graph.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = _read(file);
                foreach (Match match in ByName.Matches(text))
                {
                    int line = text.Take(match.Index).Count(c => c == '\n') + 1;
                    if (_graph.Around(file, line) is { } around && !found.Any(f => f.In == around)) found.Add((around, file, line));
                }
            }

            if (found.Count > 0) yield return new ProgramFact(null, $"makes classes by their name or loads them from files: {string.Join(", ", found.Take(3).Select(f => $"{f.In} ({At(f.File, f.Line)})"))}{(found.Count > 3 ? $" and {found.Count - 3} more" : "")}", found.Take(3).Select(f => f.In.ToString()));
        }

        static string Last(string name) => name.Substring(name.LastIndexOf('.') + 1);
    }

    /// <summary>One thing to know about a program as a whole.</summary>
    internal sealed class ProgramFact
    {
        readonly List<string> _told;

        /// <param name="about">What an answer has to say about it, or null when it need not.</param>
        /// <param name="told">An answer with one of these tells it.</param>
        public ProgramFact(string? about, string line, IEnumerable<string> told)
        {
            About = about;
            Line = line;
            _told = told.ToList();
        }

        public string? About { get; }
        public string Line { get; }

        public bool IsIn(string answer) => _told.Any(t => answer.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
