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
    /// What holds a program together beside its projects: the objects there is only one of, the places that choose a class when the
    /// program runs, and the files it reads its settings from. None of it is in a project file, and each lies in one line somewhere.
    /// </summary>
    internal sealed class ProgramFacts
    {
        const int MinChoice = 3;   // classes of one kind that a method makes, to be a choice between them
        const int MinUsers = 3;    // files that use the one object of a class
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
        readonly HashSet<string> _named = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="read">The text of a file.</param>
        public ProgramFacts(CallGraph graph, SymbolIndex index, Func<string, string> read, Func<string, string> display)
        {
            _graph = graph;
            _index = index;
            _read = read;
            _display = display;
        }

        /// <summary>The facts as lines of a list, or "" when there are none; the last ones are left out when the room ends.</summary>
        public string Write(int maxTokens, CancellationToken cancellationToken)
        {
            var lines = new List<string>();
            foreach (var line in new Func<CancellationToken, IEnumerable<string>>[] { Ones, Choices, Settings, Loads }.SelectMany(f => f(cancellationToken)))
            {
                if ((maxTokens -= TokenEstimator.Estimate(line) + 2) < 0) break;
                lines.Add("- " + line);
            }

            return string.Join("\n", lines);
        }

        /// <summary>The whole path once, then the name of the file.</summary>
        string At(string file, int line) => $"{(_named.Add(file) ? _display(file) : System.IO.Path.GetFileName(file))}:{line}";

        /// <summary>Classes of which there is one object that others take by its name: Store.Instance.</summary>
        IEnumerable<string> Ones(CancellationToken cancellationToken)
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
            if (most.Count > 0) yield return $"only one object of each, used all over: {string.Join(", ", most.Take(4).Select(o => $"{o.Type} ({At(o.File, o.Entry.Line)}, by {users[o.Type]} files)"))}{(most.Count > 4 ? $" and {most.Count - 4} more" : "")}";
        }

        /// <summary>A method that makes one of several classes of the same kind: by a switch, a chain of if, or a table.</summary>
        IEnumerable<string> Choices(CancellationToken cancellationToken)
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
                    if (kind.Key is not null && By(made.Key) is not null) found.Add((made.Key, kind.Key, kind.Types));
                }
            }

            // The one that chooses between the most, and what most of the program hangs on.
            foreach (var (member, @base, made) in found.OrderByDescending(f => f.Made.Count).GroupBy(f => f.Base).Select(g => g.First()).Take(2))
            {
                yield return $"chooses the class when the program runs: {member} ({At(member.File, member.Line)}) makes one of {made.Count} classes of {@base} ({string.Join(", ", made.Take(3))}{(made.Count > 3 ? ", ..." : "")}){By(member)}";
            }
        }

        /// <summary>" by `type`" for a switch, "" for a chain of conditions, null when nothing is chosen: all of them are made.</summary>
        string? By(CallGraph.Member member)
        {
            var (file, entry) = member.Parts[0];
            var code = CSharpStructure.Parse(string.Join("\n", _read(file).Split('\n').Skip(entry.Line - 1).Take(entry.EndLine - entry.Line + 1))).GetRoot();
            bool Makes(SyntaxNode node) => node.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Select(o => o.Type.ToString()).Distinct().Count() >= MinChoice;
            var by = code.DescendantNodes().Select(n => n is SwitchStatementSyntax s && Makes(s) ? s.Expression : n is SwitchExpressionSyntax e && Makes(e) ? e.GoverningExpression : null).FirstOrDefault(n => n is not null);
            if (by is not null) return $" by `{Regex.Replace(by.ToString().Trim('(', ')'), @"\s+", " ")}`";
            return code.DescendantNodes().OfType<IfStatementSyntax>().Count(i => i.Statement.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Any()) >= MinChoice ? "" : null;
        }

        /// <summary>Files with settings whose names stand in the code.</summary>
        IEnumerable<string> Settings(CancellationToken cancellationToken)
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
            if (files.Count > 0) yield return $"files it reads settings or data from: {string.Join(", ", files.Take(6).Select(f => $"{f.First.Name} ({(f.First.In is null ? "" : f.First.In + ", ")}{At(f.First.File, f.First.Line)})"))}{(files.Count > 6 ? $" and {files.Count - 6} more" : "")}";
        }

        /// <summary>Classes that come from a name or a file: no reference in the code leads to them.</summary>
        IEnumerable<string> Loads(CancellationToken cancellationToken)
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

            if (found.Count > 0) yield return $"makes classes by their name or loads them from files: {string.Join(", ", found.Take(3).Select(f => $"{f.In} ({At(f.File, f.Line)})"))}{(found.Count > 3 ? $" and {found.Count - 3} more" : "")}";
        }

        static string Last(string name) => name.Substring(name.LastIndexOf('.') + 1);
    }
}
