using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// How a repository is built up, for a question about the whole of it: the programs and where they start, the libraries with
    /// what uses them and their largest classes. All of it is in the project files and the code, but a solution file of a thousand
    /// lines and a README do not say it, and reading them uses up the context of a small model before it has seen any code.
    /// </summary>
    internal sealed class ProgramOverview
    {
        const int MaxProjects = 200;
        const int MaxStarts = 4;
        const int MinPrefixed = 10;

        static readonly Regex Prefix = new(@"^[A-Z][A-Z0-9]{1,9}_(?=[A-Za-z])", RegexOptions.CultureInvariant);

        sealed class Part
        {
            public Part(ProjectInfo project) => Project = project;

            public ProjectInfo Project { get; }
            public bool Runs => Project.OutputType.EndsWith("Exe", StringComparison.OrdinalIgnoreCase);
            public List<(string Name, int Lines)> Classes { get; set; } = new();
            public int Lines => Classes.Sum(c => c.Lines);
            public List<Part> Uses { get; } = new();
            public List<Part> UsedBy { get; } = new();
            public List<CallGraph.Member> Starts { get; set; } = new();

            /// <summary>PLC_, HOST_: what the names of many methods begin with says what they are for.</summary>
            public List<(string Name, int Count)> Prefixes { get; set; } = new();

            /// <summary>The projects it needs, near and far.</summary>
            public int Reach { get; set; }
        }

        readonly Func<string, string> _display;
        readonly List<Part> _parts;
        readonly int _tests;
        readonly Dictionary<string, Part> _owners = new(PathUtil.Comparer);

        /// <param name="all">The files of the repository that may be read.</param>
        public ProgramOverview(string root, IReadOnlyList<string> all, SymbolIndex index, CallGraph graph, Func<string, string> display, CancellationToken cancellationToken)
        {
            _display = display;
            var files = all.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).Take(MaxProjects).ToList();
            var projects = ProjectReader.LinkByAssembly(files.Select(f =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ProjectReader.Read(f, root);
            }).ToList());
            _tests = projects.Count(p => RequestMap.IsAside(display(p.Path)));
            _parts = projects.Where(p => !RequestMap.IsAside(display(p.Path))).Select(p => new Part(p)).ToList();

            var byPath = _parts.GroupBy(p => p.Project.Path, PathUtil.Comparer).ToDictionary(g => g.Key, g => g.First(), PathUtil.Comparer);
            var sources = new HashSet<string>(graph.Sources, PathUtil.Comparer);
            var views = all.Where(f => f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var part in _parts)
            {
                foreach (var path in part.Project.ProjectReferences)
                {
                    if (!byPath.TryGetValue(path, out var used) || used == part || part.Uses.Contains(used)) continue;
                    part.Uses.Add(used);
                    used.UsedBy.Add(part);
                }

                var own = part.Project.SourceFiles.Where(sources.Contains).ToList();
                part.Classes = own.SelectMany(f => index.Entries(f)).Where(e => e.Kind is "class" or "struct" or "record").GroupBy(e => e.Name, StringComparer.Ordinal)
                    .Select(g => (g.Key, g.Sum(e => e.EndLine - e.Line + 1))).OrderByDescending(c => c.Item2).ToList();
                foreach (var file in own) if (!_owners.ContainsKey(file)) _owners[file] = part;
                var prefixes = own.SelectMany(f => index.Entries(f)).Where(e => e.Kind == "method").Select(e => Prefix.Match(e.Name)).Where(m => m.Success).GroupBy(m => m.Value, StringComparer.Ordinal)
                    .Select(g => (g.Key, Count: g.Count())).Where(p => p.Count >= MinPrefixed).OrderByDescending(p => p.Count).ToList();
                if (prefixes.Count > 1) part.Prefixes = prefixes;
                if (part.Runs) part.Starts = StartsOf(part.Project, own, views, graph).Take(2).ToList();
            }

            foreach (var part in _parts) part.Reach = Behind(part).Count;

            // The program with the most behind it is the one a question about the whole means; tools beside it come after.
            _parts = _parts.OrderByDescending(p => p.Runs).ThenByDescending(p => p.Runs ? p.Reach : 0).ThenByDescending(p => p.Lines).ToList();
        }

        /// <summary>Where the programs start, the main one first.</summary>
        public List<CallGraph.Member> Starts => _parts.SelectMany(p => p.Starts).Take(MaxStarts).ToList();

        /// <summary>Of the main program only.</summary>
        public List<CallGraph.Member> MainStarts => _parts.Where(p => p.Starts.Count > 0).Take(1).SelectMany(p => p.Starts).ToList();

        public int Count => _parts.Count;

        /// <summary>The project of a file when the class is one of the largest in it, else null: that is what the project is for.</summary>
        public string? ProjectOf(string file, string type) => _owners.TryGetValue(file, out var part) && part.Classes.Take(3).Any(c => c.Name == type) ? part.Project.Name : null;

        static readonly Regex XamlClass = new(@"x:Class\s*=\s*""(?:[\w.]+\.)?(?<name>\w+)""", RegexOptions.CultureInvariant);
        static readonly Regex XamlStart = new(@"\bStartup\s*=\s*""(?<name>\w+)""", RegexOptions.CultureInvariant);
        static readonly Regex XamlWindow = new(@"\bStartupUri\s*=\s*""(?:.*/)?(?<name>[^""/]+)\.xaml""", RegexOptions.CultureInvariant);

        static IEnumerable<CallGraph.Member> StartsOf(ProjectInfo project, List<string> sources, List<string> views, CallGraph graph)
        {
            foreach (var file in sources) if (graph.In(file, "Main") is { } main && main.Parts[0].Entry.Signature.Contains("static ")) yield return main;

            // WPF: the compiler makes Main from App.xaml.
            foreach (var view in views.Where(v => Path.GetFileName(v).Equals("App.xaml", StringComparison.OrdinalIgnoreCase) && PathUtil.IsBelow(project.Directory, v)))
            {
                var text = TextFile.Read(view).Text;
                if (XamlClass.Match(text) is not { Success: true } app) continue;
                var type = app.Groups["name"].Value;
                if (XamlStart.Match(text) is { Success: true } startup && graph.Find(type, startup.Groups["name"].Value) is { } handler) yield return handler;
                foreach (var member in graph.Opens(type)) yield return member;
                if (XamlWindow.Match(text) is { Success: true } window) foreach (var member in graph.Opens(window.Groups["name"].Value)) yield return member;
            }
        }

        public string Write(int maxTokens)
        {
            // What the main program needs, the largest first; the small rest by name only.
            var main = _parts.Where(p => p.Starts.Count > 0).Take(1).SelectMany(Behind).ToList();
            var ordered = _parts.OrderByDescending(p => p.Runs).ThenByDescending(p => p.Runs ? p.Reach : main.Contains(p) ? 1 : 0).ThenByDescending(p => p.Lines).ToList();
            string text = "";
            foreach (var (shown, detail) in new[] { (ordered.Count, 3), (ordered.Count, 2), (16, 2), (12, 2), (10, 1), (7, 1), (5, 1) })
            {
                if (shown > ordered.Count) continue;
                var lines = ordered.Take(shown).Select(p => Line(p, detail)).ToList();
                var rest = ordered.Skip(shown).ToList();
                if (rest.Count > 0) lines.Add("Also: " + Names(rest, 40));
                if (_tests > 0) lines.Add($"{_tests} test project{(_tests == 1 ? "" : "s")}");
                text = string.Join("\n", lines.Select(l => "- " + l));
                if (TokenEstimator.Estimate(text) <= maxTokens) break;
            }

            return text;
        }

        static HashSet<Part> Behind(Part part)
        {
            var seen = new HashSet<Part>();
            var next = new Queue<Part>(part.Uses);
            while (next.Count > 0) if (next.Dequeue() is var p && seen.Add(p)) foreach (var used in p.Uses) next.Enqueue(used);
            return seen;
        }

        string Line(Part part, int detail)
        {
            var project = part.Project;
            var text = new StringBuilder(project.Name).Append(" (").Append(detail > 2 ? _display(project.Path) : _display(project.Directory) + "/").Append("): ").Append(part.Runs ? "program" : "library");
            if (part.Lines > 0) text.Append($", {part.Lines:N0} lines");
            if (part.Starts.Count > 0) text.Append(", starts in ").Append(string.Join(" and ", part.Starts.Select(s => $"{s} ({_display(s.File)}:{s.Line})")));
            var classes = part.Classes.Where(c => !part.Starts.Any(s => s.Type == c.Name)).Take(detail + 1).ToList();
            if (classes.Count > 0) text.Append("; largest classes: ").Append(string.Join(", ", classes.Select(c => c.Name)));
            if (part.Prefixes.Count > 0) text.Append("; methods begin with ").Append(string.Join(", ", part.Prefixes.Take(detail + 2).Select(p => p.Name)));
            if (part.Uses.Count > 0 && (detail > 1 || part.Runs)) text.Append("; uses ").Append(Names(part.Uses, detail * 2));
            if (part.UsedBy.Count > 0 && !part.Runs) text.Append("; used by ").Append(Names(part.UsedBy, detail));
            return text.ToString();
        }

        static string Names(List<Part> parts, int max) => string.Join(", ", parts.Take(max).Select(p => p.Project.Name)) + (parts.Count > max ? $" and {parts.Count - max} more" : "");
    }
}
