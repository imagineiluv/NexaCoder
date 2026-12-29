using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools
{
    /// <summary>Semantic find-references: compiles the repository's projects in memory and asks Roslyn what each name binds to.</summary>
    public sealed class FindReferencesTool : ITool
    {
        readonly SemanticWorkspace _workspace;
        readonly SymbolIndex _index;

        public FindReferencesTool(SemanticWorkspace workspace, SymbolIndex? index = null)
        {
            _workspace = workspace;
            _index = index ?? new SymbolIndex();
        }

        public string Name => "find_references";

        public string Description =>
            "Find every place that uses a C# symbol (method, property, field, type, constructor, local...), resolved by the compiler, " +
            "not by text: overloads, same-named members of other types and comments are told apart. Also lists overrides and " +
            "implementations. Use it before renaming a member or changing its signature. Give the name (\"Type.Member\", " +
            "\"Member\", \"Console.WriteLine\"), or the path and line where the symbol is declared or used.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("name", Schema.String("Symbol name, optionally qualified with its type or namespace."), false),
            ("path", Schema.String("File where the symbol is declared or used; with line it picks exactly one symbol."), false),
            ("line", Schema.Integer("Line in path (1-based)."), false),
            ("column", Schema.Integer("Column on that line (1-based), when the line has several identifiers and no name is given."), false));

        public string Summarize(ToolArgs args)
        {
            var name = args.GetString("name");
            var path = args.GetString("path");
            var where = path is { Length: > 0 } && args.GetInt("line") is { } line ? $"{path}:{line}" : null;
            return "find_references " + (name is { Length: > 0 } && where is not null ? $"{name} at {where}" : name ?? where ?? "");
        }

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var name = args.GetString("name")?.Trim();
            var path = args.GetString("path");
            var line = args.GetInt("line");
            var column = args.GetInt("column");
            if (string.IsNullOrEmpty(name) && (string.IsNullOrEmpty(path) || line is null))
            {
                return ToolResult.Error("Give name, or path and line (add name or column to pick an identifier on that line).");
            }

            string? file = null;
            if (!string.IsNullOrEmpty(path) && line is not null)
            {
                file = context.ResolvePath(path);
                if (!File.Exists(file)) return ToolResult.Error($"{context.Display(file)} does not exist.");
            }

            var denied = await context.AuthorizeAsync("read", context.Root, $"Search {context.Display(context.Root)}", null, cancellationToken);
            if (denied is null && file is not null && !ToolHelpers.MayShow(context, file)) denied = await context.AuthorizeAsync("read", file, $"Read {context.Display(file)}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            _workspace.MaxFileBytes = context.Limits.MaxFileBytes;
            int max = Math.Max(1, context.Limits.FindReferencesMaxResults);
            var (text, isError) = await _workspace.UseAsync(
                context.Root,
                context.Walker,
                snapshot => Run(snapshot, context, name, file, line, column, max),
                cancellationToken);
            return isError ? ToolResult.Error(text) : ToolResult.Ok(text);
        }

        (string Text, bool IsError) Run(SemanticWorkspace.Snapshot snapshot, ToolContext context, string? name, string? file, int? line, int? column, int max)
        {
            var (targets, problem, isError) = Resolve(snapshot, context, name, file, line, column);
            if (targets is null) return (problem, isError);
            var search = ReferenceFinder.Find(snapshot, targets, max);

            // The compiler reads whole projects; what the user keeps from the agent is left out of what it is told.
            int hidden = search.References.RemoveAll(h => !ToolHelpers.MayShow(context, h.File)) + search.Implementations.RemoveAll(h => !ToolHelpers.MayShow(context, h.File));
            search.Definitions.RemoveAll(h => !ToolHelpers.MayShow(context, h.File));
            var note = hidden == 0 ? "" : $"\n\n{hidden} more place{(hidden == 1 ? "" : "s")} in files that may not be read (permissions): say so when you count the uses.";
            return (Format(search, context, max) + ByName(snapshot, targets, context) + ByPutTogetherName(targets, context, search.References.Count, snapshot.CancellationToken) + note, false);
        }

        /// <summary>
        /// Calls with a name that is put together when the program runs: Run("PLC", Tags.LOAD), where Run does GetMethod(kind + "_" + name).
        /// Neither the compiler nor a search for the name finds them, and a method that is used looks as if it could be deleted.
        /// </summary>
        string ByPutTogetherName(IReadOnlyList<ISymbol> targets, ToolContext context, int references, CancellationToken cancellationToken)
        {
            const int Max = 12, MaxSources = 5000;
            if (targets.FirstOrDefault(t => t is IMethodSymbol { MethodKind: MethodKind.Ordinary }) is not { ContainingType: { Name: var type }, Name: var name }) return "";
            if (references > 0 && _index.FileCount == 0) return ""; // reading all files is worth it only for a method that looks unused
            var all = context.Walker.EnumerateFiles(context.Root).ToList();
            var compiled = CompiledFiles.Of(context.Root, all);
            var sources = all.Where(f => SyntaxChecker.IsCSharp(f) && !ProjectScanner.IsGenerated(f) && !compiled.IsLeftOut(f) && ToolHelpers.MayShow(context, f)).ToList();
            if (sources.Count > MaxSources) return "";
            _index.Refresh(sources, context.Limits.MaxFileBytes, cancellationToken);
            var graph = new CallGraph(_index, sources, cancellationToken);
            if (graph.Find(type, name) is not { } member) return "";
            var places = graph.CallersOf(member, cancellationToken).Where(p => p.PutTogether).GroupBy(p => (p.File, p.Line)).Select(g => g.First()).ToList();
            if (places.Count == 0) return "";
            return $"\n\nCalled by a name that is put together when the program runs ({places.Count}): the compiler sees no use there, but the method is used.\n" +
                string.Join("\n", places.Take(Max).Select(p => $"  {context.Display(p.File)}:{p.Line}  {Clip(TextFile.Read(p.File).Text.Split('\n')[p.Line - 1].Trim(), 140)}   ({p.How})")) +
                (places.Count > Max ? $"\n  ... and {places.Count - Max} more" : "");
        }

        /// <summary>The user's rules keep every file that declares it from the agent.</summary>
        static bool IsHidden(ISymbol symbol, ToolContext context)
        {
            var places = symbol.Locations.Where(l => l.IsInSource).ToList();
            return places.Count > 0 && places.All(l => !ToolHelpers.MayShow(context, l.SourceTree!.FilePath));
        }

        /// <summary>
        /// The places where a method is named in a text, as reflection does: GetMethod("OnStart"), Dispatch("OnStart"), Click="OnStart" in
        /// XAML. The compiler sees no use there, so without them a method that is called can look unused.
        /// </summary>
        static string ByName(SemanticWorkspace.Snapshot snapshot, IReadOnlyList<ISymbol> targets, ToolContext context)
        {
            const int Max = 12;
            if (targets.FirstOrDefault(t => t is IMethodSymbol { MethodKind: MethodKind.Ordinary }) is not { Name: var name }) return "";
            var places = new List<string>();
            var seen = new HashSet<string>(PathUtil.Comparer);
            foreach (var project in snapshot.Projects.Where(p => snapshot.Mentions(p, new[] { "\"" + name + "\"" })))
            {
                foreach (var file in project.SourceFiles.Where(f => seen.Add(f) && ToolHelpers.MayShow(context, f)))
                {
                    snapshot.CancellationToken.ThrowIfCancellationRequested();
                    if (snapshot.TextOf(project, file) is not { } text || text.IndexOf("\"" + name + "\"", StringComparison.Ordinal) < 0) continue;
                    var root = CSharpStructure.Parse(text).GetRoot(snapshot.CancellationToken);
                    var lines = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.StringLiteralToken) && t.ValueText == name).Select(t => t.GetLocation().GetLineSpan().StartLinePosition.Line).Distinct();
                    places.AddRange(lines.Select(l => $"  {context.Display(file)}:{l + 1}  {Clip(text.Split('\n')[l].Trim(), 160)}"));
                }
            }

            foreach (var target in targets.SelectMany(t => t.Locations).Where(l => l.IsInSource).Select(l => l.SourceTree!.FilePath).Where(f => f.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase)).Distinct(PathUtil.Comparer))
            {
                var view = target.Substring(0, target.Length - 3);
                if (!File.Exists(view) || !ToolHelpers.MayShow(context, view)) continue;
                var lines = TextFile.Read(view).Text.Split('\n');
                places.AddRange(Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains("\"" + name + "\"")).Select(i => $"  {context.Display(view)}:{i + 1}  {Clip(lines[i].Trim(), 160)}"));
            }

            if (places.Count == 0) return "";
            return $"\n\nNamed in a text ({places.Count}): it may be called from there by its name (reflection, XAML); read the place to be sure.\n" +
                string.Join("\n", places.Take(Max)) + (places.Count > Max ? $"\n  ... and {places.Count - Max} more" : "");
        }

        /// <summary>The symbol, or the overloads of one method, that a name or a place stands for; null with the reason.</summary>
        internal static (List<ISymbol>? Targets, string Problem, bool IsError) Resolve(SemanticWorkspace.Snapshot snapshot, ToolContext context, string? name, string? file, int? line, int? column)
        {
            var cancellationToken = snapshot.CancellationToken;
            List<ISymbol> targets;
            if (file is not null && line is not null)
            {
                var projects = snapshot.ProjectsContaining(file);
                if (projects.Count == 0)
                {
                    var names = string.Join(", ", snapshot.Projects.Take(8).Select(p => p.Name));
                    return (null, $"{context.Display(file)} is not compiled by any project ({snapshot.Projects.Count} found: {names}). Use grep for it.", true);
                }

                var compilation = snapshot.Compile(projects[0]);
                var tree = compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file));
                if (tree is null) return (null, $"{context.Display(file)} could not be read (too large?).", true);
                targets = ReferenceFinder.SymbolsAt(compilation.GetSemanticModel(tree), line.Value, column, name, out var problem, cancellationToken);
                if (targets.Count == 0) return (null, $"No symbol found: {problem}.", true);
                targets = ReferenceFinder.Distinct(targets);
                if (targets.Count > 1 && !ReferenceFinder.AreOverloads(targets)) targets = targets.Take(1).ToList();
            }
            else
            {
                var (_, simple) = CSharpStructure.SplitQuery(name!);
                var mentioning = snapshot.Projects.Where(p => snapshot.Mentions(p, new[] { simple })).ToList();
                if (mentioning.Count == 0) return (null, $"No C# file in {snapshot.Projects.Count} project(s) mentions '{simple}'.", false);
                targets = ReferenceFinder.SymbolsNamed(mentioning.Select(snapshot.Compile), name!, cancellationToken);
                if (targets.RemoveAll(t => IsHidden(t, context)) > 0 && targets.Count == 0) return (null, $"'{name}' is declared in a file that may not be read (permissions).", true);
                if (targets.Count == 0)
                {
                    return (null, $"No declaration named '{name}' was found by the compiler. Check the spelling with find_symbol or grep, or give path and line of a use.", true);
                }

                if (targets.Count > 1 && !ReferenceFinder.AreOverloads(targets))
                {
                    var sb = new StringBuilder($"'{name}' is ambiguous: {targets.Count} symbols. Call again with a qualified name, or with path and line:\n");
                    foreach (var t in targets.Take(15)) sb.Append("  ").Append(Describe(t, context)).Append('\n');
                    return (null, sb.ToString().TrimEnd(), true);
                }
            }

            return (targets, "", false);
        }

        static string Describe(ISymbol symbol, ToolContext context)
        {
            var location = symbol.Locations.Where(l => l.IsInSource).OrderBy(l => ToolHelpers.MayShow(context, l.SourceTree!.FilePath) ? 0 : 1).FirstOrDefault();
            var where = location is null
                ? $"in {symbol.ContainingAssembly?.Name ?? "a library"} (library)"
                : $"{context.Display(location.SourceTree!.FilePath)}:{location.GetLineSpan().StartLinePosition.Line + 1}";
            return $"{ReferenceFinder.KindOf(symbol)} {symbol.ToDisplayString(ReferenceFinder.Display)}  ({where})";
        }

        static string Format(ReferenceSearch search, ToolContext context, int max)
        {
            var sb = new StringBuilder();
            foreach (var t in search.Targets.Take(6)) sb.Append(Describe(t, context)).Append('\n');
            if (search.Targets.Count > 6) sb.Append($"... and {search.Targets.Count - 6} more overloads\n");
            if (search.Definitions.Count > 1) sb.Append("Declared at: ").Append(string.Join(", ", search.Definitions.Select(d => $"{context.Display(d.File)}:{d.Line}").Distinct())).Append('\n');

            int width = Math.Max(40, context.Limits.LineMaxChars);
            if (search.Implementations.Count > 0)
            {
                sb.Append($"\nOverrides / implementations ({search.Implementations.Count}):\n");
                foreach (var hit in search.Implementations.Take(max)) sb.Append($"  {context.Display(hit.File)}:{hit.Line}  [{hit.Kind}]  {Clip(hit.LineText, width)}\n");
            }

            var files = search.References.Select(r => r.File).Distinct(PathUtil.Comparer).Count();
            sb.Append(search.References.Count == 0
                ? "\nNo references found"
                : $"\nReferences: {search.References.Count} in {files} file{(files == 1 ? "" : "s")}");
            sb.Append(search.References.Count > max ? $" (showing the first {max})\n" : "\n");
            string? currentFile = null;
            foreach (var hit in search.References.Take(max))
            {
                if (!PathUtil.Comparer.Equals(hit.File, currentFile ?? ""))
                {
                    currentFile = hit.File;
                    sb.Append(context.Display(hit.File)).Append('\n');
                }

                var tags = new List<string>();
                if (hit.Kind.Length > 0) tags.Add(hit.Kind);
                if (hit.Candidate) tags.Add("not fully resolved");
                sb.Append($"  {hit.Line,5}: {Clip(hit.LineText, width)}");
                if (tags.Count > 0) sb.Append("   [").Append(string.Join(", ", tags)).Append(']');
                sb.Append('\n');
            }

            if (ReferenceFinder.CompactCallEvidence(search, context.Display, _ => true) is { } edges) sb.Append('\n').Append(edges).Append('\n');

            if (search.Unresolved > 0)
            {
                sb.Append($"\n{search.Unresolved} other use(s) of the name did not resolve to any symbol (code that does not compile, or a missing reference); grep finds them by text.\n");
            }

            if (search.SearchedProjects.Count > 0)
            {
                sb.Append("\nSearched: ").Append(string.Join(", ", search.SearchedProjects.Select(p => p.Name))).Append('\n');
                var problems = search.SearchedProjects.SelectMany(p => p.Problems.Select(x => p.Name + ": " + x)).Distinct().Take(4).ToList();
                if (problems.Count > 0) sb.Append("Incomplete: ").Append(string.Join("; ", problems)).Append('\n');
            }

            return sb.ToString().TrimEnd();
        }

        static string Clip(string text, int width) => text.Length <= width ? text : text.Substring(0, width - 3) + "...";
    }
}
