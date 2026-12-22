using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>What a rename changes; or, with <see cref="Problem"/>, why it cannot be done.</summary>
    public sealed class RenamePlan
    {
        public string? Problem { get; set; }

        /// <summary>What is renamed, for the user and the model.</summary>
        public string Symbol { get; set; } = "";

        public string OldName { get; set; } = "";

        public List<(string File, string Before, string After, int Places)> Files { get; } = new();

        /// <summary>Uses of the name that do not resolve to anything, so nobody knows whether they are this symbol.</summary>
        public int Unresolved { get; set; }

        /// <summary>What the compiler could not see ("Shop: packages not restored").</summary>
        public List<string> Incomplete { get; } = new();
    }

    /// <summary>
    /// Renames a C# symbol wherever the compiler says it is used: calls, overrides, interface members and their implementations,
    /// constructors, attributes, nameof and cref. The renamed code is compiled in memory first, so a rename that would break
    /// something changes nothing.
    /// </summary>
    public static class Renamer
    {
        const int MaxReferences = 100_000;

        public static RenamePlan Plan(SemanticWorkspace.Snapshot snapshot, IReadOnlyList<ISymbol> targets, string newName)
        {
            var plan = new RenamePlan();
            var token = snapshot.CancellationToken;
            var first = targets[0];
            var oldName = Short(first.Name);
            plan.OldName = oldName;
            plan.Symbol = $"{ReferenceFinder.KindOf(first)} {first.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}";
            if (first is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor }) return Fail("a constructor has the name of its type: rename the type");
            if (first is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.LocalFunction or MethodKind.ReducedExtension or MethodKind.ExplicitInterfaceImplementation) } or IPropertySymbol { IsIndexer: true })
            {
                return Fail("it has no name of its own");
            }

            if (first is INamespaceSymbol) return Fail("namespaces cannot be renamed with this tool");
            if (!SyntaxFacts.IsValidIdentifier(newName) || SyntaxFacts.GetKeywordKind(newName) != SyntaxKind.None) return Fail($"'{newName}' is not a valid C# name");
            if (newName == oldName) return Fail("that is its name already");

            // Overrides and interface members share one name, whichever of them was asked for.
            var symbols = targets.ToList();
            var keys = new HashSet<string>(symbols.Select(s => ReferenceFinder.Key(s) ?? ""), StringComparer.Ordinal);
            ReferenceSearch search;
            while (true)
            {
                for (int i = 0; i < symbols.Count; i++)
                {
                    foreach (var parent in Declares(symbols[i])) Include(parent);
                }

                if (symbols.FirstOrDefault(s => !s.Locations.Any(l => l.IsInSource)) is { } library)
                {
                    return Fail($"{library.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)} is declared in a library ({library.ContainingAssembly?.Name})");
                }

                search = ReferenceFinder.Find(snapshot, symbols, MaxReferences);
                int before = symbols.Count;
                foreach (var hit in search.Implementations.Where(h => h.Kind is "override" or "implements"))
                {
                    if (Model(snapshot, hit.File) is not { } model) continue;
                    if (ReferenceFinder.SymbolsAt(model, hit.Line, hit.Column, null, out _, token).FirstOrDefault() is { } symbol and not INamedTypeSymbol) Include(symbol);
                }

                if (symbols.Count == before) break;
            }

            plan.Unresolved = search.Unresolved;
            plan.Incomplete.AddRange(search.SearchedProjects.SelectMany(p => p.Problems.Select(x => p.Name + ": " + x)).Distinct());

            var places = new Dictionary<string, SortedSet<int>>(PathUtil.Comparer);
            foreach (var hit in search.Definitions.Concat(search.References)) Place(hit.File, Text(snapshot, hit.File)!.Lines[hit.Line - 1].Start + hit.Column - 1);
            foreach (var declaration in symbols.OfType<INamedTypeSymbol>().SelectMany(t => t.DeclaringSyntaxReferences).Select(r => r.GetSyntax(token)).OfType<TypeDeclarationSyntax>())
            {
                foreach (var member in declaration.Members)
                {
                    if (member is ConstructorDeclarationSyntax ctor) Place(ctor.SyntaxTree.FilePath, ctor.Identifier.SpanStart);
                    if (member is DestructorDeclarationSyntax dtor) Place(dtor.SyntaxTree.FilePath, dtor.Identifier.SpanStart);
                }
            }

            foreach (var project in search.SearchedProjects) DocComments(snapshot.Compile(project));

            if (Conflict(snapshot, symbols, places, newName) is { } conflict) return Fail(conflict);

            var updated = new Dictionary<string, SourceText>(PathUtil.Comparer);
            foreach (var pair in places.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                var root = Tree(snapshot, pair.Key)!.GetRoot(token);
                var changes = new List<TextChange>();
                foreach (var position in pair.Value)
                {
                    var name = root.FindToken(position, findInsideTrivia: true);
                    if (!name.IsKind(SyntaxKind.IdentifierToken) || name.SpanStart != position) return Fail($"the name at {pair.Key}, position {position} could not be read");
                    changes.Add(new TextChange(name.Span, NewText(name.ValueText)));
                }

                var text = Text(snapshot, pair.Key)!;
                updated[pair.Key] = text.WithChanges(changes);
                plan.Files.Add((pair.Key, text.ToString(), updated[pair.Key].ToString(), changes.Count));
            }

            var errors = NewErrors(snapshot, updated);
            if (errors.Count == 0) return plan;
            plan.Files.Clear();
            return Fail("the code would not compile any more:\n" + string.Join("\n", errors.Take(5).Select(d =>
                $"  {d.Location.SourceTree!.FilePath}:{d.Location.GetLineSpan().StartLinePosition.Line + 1}: {d.Id} {d.GetMessage()}")));

            RenamePlan Fail(string problem)
            {
                plan.Problem = problem;
                return plan;
            }

            void Include(ISymbol symbol)
            {
                symbol = ReferenceFinder.Normalize(symbol);
                if (keys.Add(ReferenceFinder.Key(symbol) ?? "")) symbols.Add(symbol);
            }

            void Place(string file, int position)
            {
                if (!places.TryGetValue(file, out var list)) places[file] = list = new SortedSet<int>();
                list.Add(position);
            }

            // [Slow] stands for SlowAttribute.
            string NewText(string written) =>
                written == oldName || !newName.EndsWith("Attribute", StringComparison.Ordinal) || newName.Length == "Attribute".Length
                    ? newName
                    : newName.Substring(0, newName.Length - "Attribute".Length);

            void DocComments(CSharpCompilation compilation)
            {
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (tree.FilePath.Length == 0 || tree.GetText(token).ToString() is var text && (text.IndexOf("cref", StringComparison.Ordinal) < 0 || text.IndexOf(oldName, StringComparison.Ordinal) < 0)) continue;
                    SemanticModel? model = null;
                    foreach (var name in tree.GetRoot(token).DescendantNodes(descendIntoTrivia: true).OfType<SimpleNameSyntax>())
                    {
                        if (name.Identifier.ValueText != oldName || !name.Ancestors().Any(a => a is CrefSyntax)) continue;
                        var info = (model ??= compilation.GetSemanticModel(tree)).GetSymbolInfo(name, token);
                        var found = info.Symbol is { } one ? new[] { one } : info.CandidateSymbols.ToArray();
                        if (found.Any(s => ReferenceFinder.Key(s) is { } key && keys.Contains(key))) Place(tree.FilePath, name.Identifier.SpanStart);
                    }
                }
            }
        }

        static string Short(string name) => name.Substring(name.LastIndexOf('.') + 1);

        /// <summary>The members a member overrides or implements.</summary>
        static IEnumerable<ISymbol> Declares(ISymbol symbol)
        {
            ISymbol? overridden = symbol switch
            {
                IMethodSymbol m => m.OverriddenMethod,
                IPropertySymbol p => p.OverriddenProperty,
                IEventSymbol e => e.OverriddenEvent,
                _ => null,
            };
            if (overridden is not null) yield return overridden;
            if (symbol is not (IMethodSymbol or IPropertySymbol or IEventSymbol) || symbol.ContainingType is not { TypeKind: not TypeKind.Interface } type) yield break;
            foreach (var member in type.AllInterfaces.SelectMany(i => i.GetMembers(Short(symbol.Name))))
            {
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member), symbol)) yield return member;
            }
        }

        /// <summary>A place where the new name already means something else, so the code could compile and do another thing.</summary>
        static string? Conflict(SemanticWorkspace.Snapshot snapshot, List<ISymbol> symbols, Dictionary<string, SortedSet<int>> places, string newName)
        {
            bool isType = symbols[0] is INamedTypeSymbol;
            foreach (var symbol in symbols)
            {
                var others = symbol.ContainingSymbol is INamedTypeSymbol type ? AllMembers(type, newName)
                    : symbol is INamedTypeSymbol { ContainingNamespace: { } space } ? space.GetMembers(newName)
                    : Enumerable.Empty<ISymbol>();
                if (others.FirstOrDefault() is { } other) return $"there is already a {ReferenceFinder.KindOf(other)} {other.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}";
            }

            foreach (var pair in places)
            {
                var model = Model(snapshot, pair.Key)!;
                var root = model.SyntaxTree.GetRoot(snapshot.CancellationToken);
                foreach (var position in pair.Value)
                {
                    var node = root.FindToken(position).Parent;

                    // After a dot only members count, and those were looked at above.
                    if (node is null || node.Parent is MemberAccessExpressionSyntax access && access.Name == node || node.Parent is MemberBindingExpressionSyntax or QualifiedNameSyntax or NameColonSyntax) continue;
                    if (node is MemberDeclarationSyntax) continue;
                    var found = model.LookupSymbols(position, name: newName).FirstOrDefault(s => isType || s is not (INamespaceOrTypeSymbol));
                    if (found is null) continue;
                    var line = model.SyntaxTree.GetText().Lines.GetLineFromPosition(position).LineNumber + 1;
                    return $"at {pair.Key}:{line} the name {newName} already means the {ReferenceFinder.KindOf(found)} {found.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}";
                }
            }

            return null;
        }

        static IEnumerable<ISymbol> AllMembers(INamedTypeSymbol type, string name)
        {
            for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
            {
                foreach (var member in t.GetMembers(name)) yield return member;
            }

            foreach (var member in type.AllInterfaces.SelectMany(i => i.GetMembers(name))) yield return member;
        }

        /// <summary>Compiles the changed projects, and those they depend on, with the new texts. A rename moves no line, so errors compare by place.</summary>
        static List<Diagnostic> NewErrors(SemanticWorkspace.Snapshot snapshot, Dictionary<string, SourceText> updated)
        {
            var token = snapshot.CancellationToken;
            var done = new Dictionary<string, CSharpCompilation>(PathUtil.Comparer);
            var added = new List<Diagnostic>();
            foreach (var project in snapshot.Projects.Where(p => p.SourceFiles.Any(updated.ContainsKey)))
            {
                var known = new HashSet<(string, string, int)>(Errors(snapshot.Compile(project)).Select(Place));
                added.AddRange(Errors(Updated(project)).Where(d => !known.Contains(Place(d))));
            }

            return added;

            IEnumerable<Diagnostic> Errors(CSharpCompilation compilation) =>
                compilation.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.IsInSource);

            static (string, string, int) Place(Diagnostic d) => (d.Id, d.Location.SourceTree!.FilePath, d.Location.GetLineSpan().StartLinePosition.Line);

            CSharpCompilation Updated(ProjectInfo project)
            {
                if (done.TryGetValue(project.Path, out var ready)) return ready;
                var compilation = snapshot.Compile(project);
                done[project.Path] = compilation; // projects that refer to each other
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (updated.TryGetValue(tree.FilePath, out var text)) compilation = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(text));
                }

                foreach (var dependency in project.ProjectReferences.Select(snapshot.Find))
                {
                    if (dependency is null) continue;
                    var old = snapshot.Compile(dependency);
                    var now = Updated(dependency);
                    if (ReferenceEquals(old, now)) continue;
                    var reference = compilation.References.OfType<CompilationReference>().FirstOrDefault(r => ReferenceEquals(r.Compilation, old));
                    if (reference is not null) compilation = compilation.ReplaceReference(reference, now.ToMetadataReference());
                }

                return done[project.Path] = compilation;
            }
        }

        static SyntaxTree? Tree(SemanticWorkspace.Snapshot snapshot, string file) =>
            snapshot.ProjectsContaining(file).FirstOrDefault() is { } project
                ? snapshot.Compile(project).SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file))
                : null;

        static SourceText? Text(SemanticWorkspace.Snapshot snapshot, string file) => Tree(snapshot, file)?.GetText(snapshot.CancellationToken);

        static SemanticModel? Model(SemanticWorkspace.Snapshot snapshot, string file) =>
            snapshot.ProjectsContaining(file).FirstOrDefault() is { } project && Tree(snapshot, file) is { } tree ? snapshot.Compile(project).GetSemanticModel(tree) : null;
    }
}
