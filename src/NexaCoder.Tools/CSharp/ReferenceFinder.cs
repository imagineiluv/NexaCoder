using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    public sealed record ReferenceHit(string File, int Line, int Column, string LineText, string Kind, bool Candidate)
    {
        public string? EnclosingMember { get; init; }
        public string? BoundMember { get; init; }
    }

    public sealed class ReferenceSearch
    {
        public List<ISymbol> Targets { get; } = new();

        public List<ReferenceHit> Definitions { get; } = new();

        public List<ReferenceHit> References { get; } = new();

        /// <summary>Overrides and implementations of the targets (for virtual, abstract and interface members, and types).</summary>
        public List<ReferenceHit> Implementations { get; } = new();

        /// <summary>Places that use the name but did not resolve to any symbol (missing references, broken code).</summary>
        public int Unresolved { get; set; }

        public List<ProjectInfo> SearchedProjects { get; } = new();
    }

    /// <summary>Semantic symbol lookup and find-references over a <see cref="SemanticWorkspace.Snapshot"/>.</summary>
    public static class ReferenceFinder
    {
        public static readonly SymbolDisplayFormat Display = SymbolDisplayFormat.CSharpErrorMessageFormat
            .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType)
            .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut);

        // ---- symbol identity across compilations ----

        public static ISymbol Normalize(ISymbol symbol)
        {
            var s = symbol;
            if (s is IAliasSymbol alias) s = alias.Target;
            if (s is IMethodSymbol method)
            {
                if (method.ReducedFrom is not null) method = method.ReducedFrom;
                if (method.PartialDefinitionPart is not null) method = method.PartialDefinitionPart;
                s = method;
            }

            if (s is IPropertySymbol { PartialDefinitionPart: { } definition }) s = definition;
            return s.OriginalDefinition;
        }

        /// <summary>A key that is the same for a symbol seen from any project: documentation id plus assembly, or the declaration's place.</summary>
        public static string? Key(ISymbol symbol)
        {
            var s = Normalize(symbol);
            if (s.Kind is SymbolKind.Local or SymbolKind.Parameter or SymbolKind.RangeVariable or SymbolKind.Label or SymbolKind.TypeParameter)
            {
                var location = s.Locations.FirstOrDefault(l => l.IsInSource);
                return location is null ? null : $"{s.Kind}:{location.SourceTree!.FilePath}:{location.SourceSpan.Start}";
            }

            var id = s.GetDocumentationCommentId();
            return id is null ? null : id + "|" + (s.ContainingAssembly?.Name ?? "");
        }

        public static string KindOf(ISymbol symbol) => symbol switch
        {
            IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "constructor",
            IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } => "operator",
            IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "local function",
            IMethodSymbol { IsExtensionMethod: true } => "extension method",
            IMethodSymbol => "method",
            IPropertySymbol { IsIndexer: true } => "indexer",
            IPropertySymbol => "property",
            IFieldSymbol { IsConst: true } => "constant",
            IFieldSymbol { ContainingType: { TypeKind: TypeKind.Enum } } => "enum member",
            IFieldSymbol => "field",
            IEventSymbol => "event",
            INamedTypeSymbol t => t.IsRecord ? "record" : t.TypeKind.ToString().ToLowerInvariant(),
            ILocalSymbol => "local",
            IParameterSymbol => "parameter",
            INamespaceSymbol => "namespace",
            _ => symbol.Kind.ToString().ToLowerInvariant(),
        };

        // ---- finding the symbol ----

        /// <summary>The symbol(s) at a place in a file: on a declaration, its symbol; on a use, what it binds to.</summary>
        public static List<ISymbol> SymbolsAt(SemanticModel model, int line, int? column, string? name, out string? problem, CancellationToken cancellationToken)
        {
            problem = null;
            var tree = model.SyntaxTree;
            var text = tree.GetText(cancellationToken);
            if (line < 1 || line > text.Lines.Count)
            {
                problem = $"line {line} is outside the file (it has {text.Lines.Count} lines)";
                return new List<ISymbol>();
            }

            var span = text.Lines[line - 1].Span;
            var root = tree.GetRoot(cancellationToken);
            var tokens = root.DescendantTokens(span).Where(t => span.IntersectsWith(t.Span) && t.IsKind(SyntaxKind.IdentifierToken)).ToList();

            var simple = string.IsNullOrEmpty(name) ? null : SimpleName(name!);
            int? position = column is { } c ? Math.Min(span.End, span.Start + Math.Max(0, c - 1)) : null;
            var atColumn = position is { } p
                ? tokens.FirstOrDefault(t => t.Span.Start <= p && p <= t.Span.End && (simple is null || t.ValueText == simple))
                : default;
            if (atColumn.IsKind(SyntaxKind.IdentifierToken))
            {
                tokens = new List<SyntaxToken> { atColumn };
            }
            else if (simple is not null)
            {
                // The name on the line; with a column that misses it, the occurrence nearest to the column.
                var named = tokens.Where(t => t.ValueText == simple).OrderBy(t => position is { } at ? Math.Abs(t.SpanStart - at) : 0).ToList();
                if (named.Count == 0)
                {
                    problem = $"'{simple}' does not appear on line {line}: \"{text.Lines[line - 1].ToString().Trim()}\"";
                    return new List<ISymbol>();
                }

                tokens = named;
            }
            else if (position is not null)
            {
                problem = $"no identifier at line {line}, column {column}: \"{text.Lines[line - 1].ToString().Trim()}\"";
                return new List<ISymbol>();
            }
            else
            {
                // Without a name, a declaration on the line wins over the identifiers it uses.
                var declared = tokens.Where(t => model.GetDeclaredSymbol(t.Parent!, cancellationToken) is not null).ToList();
                if (declared.Count > 0) tokens = declared;
            }

            foreach (var token in tokens)
            {
                var symbols = SymbolsFor(model, token, cancellationToken);
                if (symbols.Count > 0) return symbols;
            }

            problem = tokens.Count == 0
                ? $"no identifier on line {line}: \"{text.Lines[line - 1].ToString().Trim()}\""
                : $"'{tokens[0].ValueText}' on line {line} does not resolve to a symbol (broken code or a missing reference?)";
            return new List<ISymbol>();
        }

        static List<ISymbol> SymbolsFor(SemanticModel model, SyntaxToken token, CancellationToken cancellationToken)
        {
            var node = token.Parent;
            if (node is null) return new List<ISymbol>();
            var declared = model.GetDeclaredSymbol(node, cancellationToken);
            if (declared is not null) return new List<ISymbol> { declared };
            var info = model.GetSymbolInfo(node, cancellationToken);
            if (info.Symbol is not null) return new List<ISymbol> { info.Symbol };
            return info.CandidateSymbols.ToList();
        }

        /// <summary>
        /// Source declarations named like the query ("Submit", "OrderService.Submit", "Shop.Orders.OrderService"),
        /// then types and members of referenced assemblies ("System.Console.WriteLine", "Console.WriteLine").
        /// </summary>
        public static List<ISymbol> SymbolsNamed(IEnumerable<CSharpCompilation> compilations, string query, CancellationToken cancellationToken)
        {
            var (container, name) = CSharpStructure.SplitQuery(query);
            var list = compilations.ToList();
            var found = new List<ISymbol>();
            foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
            {
                foreach (var compilation in list)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var symbol in compilation.GetSymbolsWithName(n => n.Equals(name, comparison), SymbolFilter.TypeAndMember, cancellationToken))
                    {
                        if (symbol is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove }) continue;
                        if (container is null || ContainerMatches(symbol, container, comparison)) found.Add(symbol);
                    }
                }

                if (found.Count > 0) break;
            }

            if (found.Count == 0)
            {
                foreach (var compilation in list)
                {
                    found.AddRange(MetadataSymbols(compilation, container, name));
                    if (found.Count > 0) break;
                }
            }

            return Distinct(found);
        }

        /// <summary>Public types and members of referenced assemblies: "System.Text.StringBuilder", "StringBuilder", "Console.WriteLine".</summary>
        static IEnumerable<ISymbol> MetadataSymbols(CSharpCompilation compilation, string? container, string name)
        {
            if (compilation.GetTypeByMetadataName(container is null ? name : container + "." + name) is { } exact) return new ISymbol[] { exact };
            if (container is null) return TypesNamed(compilation, name, null);

            // The container is a type: by full name, or by its name and the end of its namespace.
            var types = compilation.GetTypeByMetadataName(container) is { } byFullName
                ? new List<INamedTypeSymbol> { byFullName }
                : TypesNamed(compilation, container.Split('.').Last(), container);
            var members = types
                .SelectMany(t => t.GetMembers(name))
                .Where(m => !(m is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove }))
                .Cast<ISymbol>()
                .ToList();
            if (members.Count > 0) return members;

            // Or the container is a namespace and the name a type in it ("Text.StringBuilder").
            return TypesNamed(compilation, name, container + "." + name);
        }

        /// <summary>Public types named <paramref name="name"/> in referenced assemblies whose full name ends with <paramref name="suffix"/>.</summary>
        static List<INamedTypeSymbol> TypesNamed(CSharpCompilation compilation, string name, string? suffix)
        {
            var found = new List<INamedTypeSymbol>();
            var pending = new Stack<INamespaceOrTypeSymbol>();
            pending.Push(compilation.GlobalNamespace);
            while (pending.Count > 0 && found.Count < 20)
            {
                var current = pending.Pop();
                foreach (var member in current.GetMembers())
                {
                    if (member is INamespaceSymbol ns) pending.Push(ns);
                    else if (member is INamedTypeSymbol type && type.DeclaredAccessibility == Accessibility.Public && !type.Locations.Any(l => l.IsInSource))
                    {
                        if (type.Name == name)
                        {
                            var full = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
                            if (suffix is null || full == suffix || full.EndsWith("." + suffix, StringComparison.Ordinal)) found.Add(type);
                        }

                        if (type.GetTypeMembers().Length > 0) pending.Push(type);
                    }
                }
            }

            return found;
        }

        static bool ContainerMatches(ISymbol symbol, string container, StringComparison comparison)
        {
            var parent = symbol.ContainingSymbol;
            if (parent is null) return false;
            var full = parent.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            return full.Equals(container, comparison) || full.EndsWith("." + container, comparison);
        }

        public static List<ISymbol> Distinct(IEnumerable<ISymbol> symbols)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<ISymbol>();
            foreach (var s in symbols)
            {
                var normalized = Normalize(s);
                var key = Key(normalized) ?? normalized.ToDisplayString();
                if (seen.Add(key)) result.Add(normalized);
            }

            return result;
        }

        /// <summary>True for the overloads of one method (or one indexer) in one type: searched together.</summary>
        public static bool AreOverloads(IReadOnlyList<ISymbol> symbols) =>
            symbols.Count > 1
            && symbols.All(s => s.Kind == symbols[0].Kind && s.Name == symbols[0].Name)
            && symbols.Select(s => s.ContainingType?.ToDisplayString() ?? "").Distinct().Count() == 1;

        // ---- finding the references ----

        public static ReferenceSearch Find(SemanticWorkspace.Snapshot snapshot, IReadOnlyList<ISymbol> targets, int maxResults)
        {
            var cancellationToken = snapshot.CancellationToken;
            var search = new ReferenceSearch();
            search.Targets.AddRange(targets);
            var keys = new HashSet<string>(targets.Select(Key).Where(k => k is not null).Select(k => k!), StringComparer.Ordinal);
            var typeKeys = new HashSet<string>(targets.OfType<INamedTypeSymbol>().Select(t => Key(t)).Where(k => k is not null).Select(k => k!), StringComparer.Ordinal);
            bool wantsConstructor = targets.Any(t => t is IMethodSymbol { MethodKind: MethodKind.Constructor });
            bool wantsIndexer = targets.Any(t => t is IPropertySymbol { IsIndexer: true });
            bool wantsImplementations = targets.Any(t => t.IsVirtual || t.IsAbstract || t.IsOverride || t.ContainingType?.TypeKind == TypeKind.Interface);
            bool implementsInterface = targets.Any(t => t.ContainingType?.TypeKind == TypeKind.Interface);

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in targets)
            {
                if (t is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor) names.Add(ctor.ContainingType.Name);
                else if (!(t is IPropertySymbol { IsIndexer: true })) names.Add(t.Name);
                if (t is INamedTypeSymbol type && type.Name.EndsWith("Attribute", StringComparison.Ordinal) && type.Name.Length > "Attribute".Length)
                {
                    names.Add(type.Name.Substring(0, type.Name.Length - "Attribute".Length));
                }
            }

            foreach (var t in targets)
            {
                foreach (var location in t.Locations.Where(l => l.IsInSource)) search.Definitions.Add(Hit(location.SourceTree!, location.SourceSpan.Start, "definition", false));
            }

            // Projects to search: the defining project and those that reference it; for library symbols, every project.
            var scope = new List<ProjectInfo>();
            var definingAssemblies = targets.Select(t => t.ContainingAssembly?.Name).Where(n => n is not null).Distinct().ToList();
            foreach (var assembly in definingAssemblies)
            {
                var project = snapshot.ProjectForAssembly(assembly!);
                if (project is null || targets.Any(t => t.Locations.All(l => !l.IsInSource)))
                {
                    scope = snapshot.Projects.ToList();
                    break;
                }

                foreach (var p in snapshot.WithDependents(project))
                {
                    if (!scope.Contains(p)) scope.Add(p);
                }
            }

            if (scope.Count == 0) scope = snapshot.Projects.ToList(); // locals, parameters: their own project is among them
            var words = names.ToList();
            if (wantsConstructor) words.Add("new(");
            if (wantsIndexer) words.Add("[");

            var seen = new HashSet<(string, int)>();
            foreach (var project in scope)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!snapshot.Mentions(project, words)) continue;
                search.SearchedProjects.Add(project);
                var compilation = snapshot.Compile(project);
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (tree.FilePath.Length == 0) continue;
                    var text = tree.GetText(cancellationToken).ToString();
                    if (!words.Any(w => text.IndexOf(w, StringComparison.Ordinal) >= 0)) continue;
                    var model = compilation.GetSemanticModel(tree);
                    bool singleOwner = snapshot.ProjectsContaining(tree.FilePath).Count == 1;
                    foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        switch (node)
                        {
                            case SimpleNameSyntax simple when names.Contains(simple.Identifier.ValueText):
                                CheckName(simple);
                                break;
                            case ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax when wantsConstructor:
                                CheckNode(node, node.GetFirstToken().SpanStart, node is ConstructorInitializerSyntax ? "base call" : "new");
                                break;
                            case ElementAccessExpressionSyntax access when wantsIndexer:
                                CheckNode(access, access.ArgumentList.SpanStart, "index");
                                break;
                            case MemberDeclarationSyntax or VariableDeclaratorSyntax when wantsImplementations || typeKeys.Count > 0:
                                CheckImplementation(node);
                                break;
                        }
                    }

                    void CheckName(SimpleNameSyntax simple)
                    {
                        var info = model.GetSymbolInfo(simple, cancellationToken);
                        if (wantsConstructor && simple.Parent is ObjectCreationExpressionSyntax creation && creation.Type == simple)
                        {
                            var ctorInfo = model.GetSymbolInfo(creation, cancellationToken);
                            if (Matches(ctorInfo, out var ctorCandidate, out _))
                            {
                                Add(simple.Identifier.SpanStart, "new", ctorCandidate, ctorInfo.Symbol);
                                return;
                            }
                        }

                        if (Matches(info, out var candidate, out var via))
                        {
                            Add(simple.Identifier.SpanStart, Classify(simple) + via, candidate, info.Symbol);
                        }
                        else if (info.Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } attributeCtor
                                 && simple.Parent is AttributeSyntax or QualifiedNameSyntax { Parent: AttributeSyntax }
                                 && Key(attributeCtor.ContainingType) is { } typeKey && typeKeys.Contains(typeKey))
                        {
                            Add(simple.Identifier.SpanStart, "attribute", false);
                        }
                        else if (info.Symbol is null && info.CandidateSymbols.IsEmpty && !IsDeclarationName(simple))
                        {
                            search.Unresolved++;
                        }
                    }

                    void CheckNode(SyntaxNode n, int position, string kind)
                    {
                        var info = model.GetSymbolInfo(n, cancellationToken);
                        if (Matches(info, out var candidate, out _)) Add(position, kind, candidate, info.Symbol);
                    }

                    void CheckImplementation(SyntaxNode n)
                    {
                        var declared = model.GetDeclaredSymbol(n, cancellationToken);
                        if (declared is null || !names.Contains(MemberName(declared)) && !(declared is INamedTypeSymbol)) return;
                        var how = ImplementationOf(declared, keys, typeKeys);
                        if (how is null) return;
                        var location = declared.Locations.FirstOrDefault(l => l.IsInSource && l.SourceTree == tree);
                        if (location is null) return;
                        var hit = Hit(tree, location.SourceSpan.Start, how, false);
                        if (!search.Implementations.Contains(hit)) search.Implementations.Add(hit);
                    }

                    void Add(int position, string kind, bool candidate, ISymbol? bound = null)
                    {
                        if (!seen.Add((tree.FilePath, position))) return;
                        var hit = Hit(tree, position, kind, candidate);
                        if (singleOwner && !candidate && bound is IMethodSymbol && (kind.StartsWith("call", StringComparison.Ordinal) || kind is "new" or "base call") &&
                            model.GetEnclosingSymbol(position, cancellationToken) is { } enclosing)
                            hit = hit with { EnclosingMember = Normalize(enclosing).ToDisplayString(Display), BoundMember = Normalize(bound).ToDisplayString(Display) };
                        search.References.Add(hit);
                    }
                }

                if (search.References.Count >= maxResults * 4) break;
            }

            search.References.Sort(ByPlace);
            search.Implementations.Sort(ByPlace);
            return search;

            bool Matches(SymbolInfo info, out bool candidate, out string via)
            {
                candidate = false;
                via = "";
                if (info.Symbol is not null) return IsTarget(info.Symbol, out via);
                foreach (var s in info.CandidateSymbols)
                {
                    if (IsTarget(s, out via))
                    {
                        candidate = true;
                        return true;
                    }
                }

                return false;
            }

            bool IsTarget(ISymbol symbol, out string via)
            {
                via = "";
                if (Key(symbol) is { } key && keys.Contains(key)) return true;

                // A call through an override is a call of the overridden member too.
                for (var o = Overridden(Normalize(symbol)); o is not null; o = Overridden(o))
                {
                    if (Key(o) is { } k && keys.Contains(k))
                    {
                        via = " (through an override)";
                        return true;
                    }
                }

                // And a call of an implementation, of the interface member it implements.
                if (implementsInterface && ImplementsTarget(Normalize(symbol), keys))
                {
                    via = " (through an implementation)";
                    return true;
                }

                return false;
            }
        }

        /// <summary>Who calls which overload, as the compiler binds the calls; a few of them, no complete call graph.</summary>
        public static string? CompactCallEvidence(ReferenceSearch search, Func<string, string> display, Func<string, bool> allowed, int maxChars = 1000)
        {
            var confirmed = search.References.Where(h => !h.Candidate && h.EnclosingMember is not null && h.BoundMember is not null && allowed(h.File))
                .GroupBy(h => (h.EnclosingMember, h.BoundMember)).ToList();
            var sb = new StringBuilder("Compiler-bound call edges (selected static evidence; read code before changes):");
            int count = 0;
            foreach (var group in confirmed.Take(12))
            {
                var h = group.First();
                var line = $"\n- {h.EnclosingMember} -> {h.BoundMember} ({display(h.File)}:{h.Line}" +
                    (group.Count() > 1 ? $", {group.Count()} observed calls)" : ")");
                if (sb.Length + line.Length > maxChars) continue;
                sb.Append(line);
                if (++count == 8) break;
            }
            return count == 0 ? null : sb.ToString();
        }

        static int ByPlace(ReferenceHit a, ReferenceHit b)
        {
            int byFile = string.Compare(a.File, b.File, StringComparison.OrdinalIgnoreCase);
            if (byFile != 0) return byFile;
            return a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Column.CompareTo(b.Column);
        }

        static ISymbol? Overridden(ISymbol symbol) => symbol switch
        {
            IMethodSymbol m => m.OverriddenMethod,
            IPropertySymbol p => p.OverriddenProperty,
            IEventSymbol e => e.OverriddenEvent,
            _ => null,
        };

        /// <summary>"override", "implements" or "derives", when the declared symbol overrides, implements or derives from a target.</summary>
        static string? ImplementationOf(ISymbol declared, HashSet<string> keys, HashSet<string> typeKeys)
        {
            if (declared is INamedTypeSymbol type)
            {
                if (typeKeys.Count == 0) return null;
                for (var b = type.BaseType; b is not null; b = b.BaseType)
                {
                    if (Key(b) is { } k && typeKeys.Contains(k)) return "derives";
                }

                return type.AllInterfaces.Any(i => Key(i) is { } k && typeKeys.Contains(k)) ? "implements" : null;
            }

            for (var o = Overridden(declared); o is not null; o = Overridden(o))
            {
                if (Key(o) is { } k && keys.Contains(k)) return "override";
            }

            return ImplementsTarget(declared, keys) ? "implements" : null;
        }

        /// <summary>True when the member implements one of the target interface members, explicitly or implicitly.</summary>
        static bool ImplementsTarget(ISymbol declared, HashSet<string> keys)
        {
            var explicitImplementations = declared switch
            {
                IMethodSymbol m => m.ExplicitInterfaceImplementations.Cast<ISymbol>(),
                IPropertySymbol p => p.ExplicitInterfaceImplementations.Cast<ISymbol>(),
                IEventSymbol e => e.ExplicitInterfaceImplementations.Cast<ISymbol>(),
                _ => Enumerable.Empty<ISymbol>(),
            };
            if (explicitImplementations.Any(i => Key(i) is { } k && keys.Contains(k))) return true;

            var containing = declared.ContainingType;
            if (containing is null) return false;
            foreach (var iface in containing.AllInterfaces)
            {
                foreach (var member in iface.GetMembers(declared.Name))
                {
                    if (Key(member) is { } k && keys.Contains(k)
                        && SymbolEqualityComparer.Default.Equals(containing.FindImplementationForInterfaceMember(member), declared))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>"Area" for an explicit implementation named "Shapes.IShape.Area".</summary>
        static string MemberName(ISymbol symbol)
        {
            int dot = symbol.Name.LastIndexOf('.');
            return dot > 0 ? symbol.Name.Substring(dot + 1) : symbol.Name;
        }

        static bool IsDeclarationName(SimpleNameSyntax name) =>
            name.Parent is NameColonSyntax or NameEqualsSyntax || name.Ancestors().Any(a => a is UsingDirectiveSyntax or BaseNamespaceDeclarationSyntax);

        /// <summary>How a name is used: call, new, write, base type, attribute, type, nameof, using, or "".</summary>
        public static string Classify(SimpleNameSyntax name)
        {
            SyntaxNode n = name;
            while (n.Parent is QualifiedNameSyntax q && q.Right == n
                   || n.Parent is MemberAccessExpressionSyntax m && m.Name == n
                   || n.Parent is MemberBindingExpressionSyntax
                   || n.Parent is AliasQualifiedNameSyntax a && a.Name == n)
            {
                n = n.Parent;
            }

            if (n.Parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == n) n = conditional;
            var parent = n.Parent;
            switch (parent)
            {
                case InvocationExpressionSyntax invocation when invocation.Expression == n:
                    return invocation.Expression is IdentifierNameSyntax { Identifier: { ValueText: "nameof" } } ? "nameof" : "call";
                case ObjectCreationExpressionSyntax:
                    return "new";
                case SimpleBaseTypeSyntax or PrimaryConstructorBaseTypeSyntax:
                    return "base type";
                case AttributeSyntax:
                    return "attribute";
                case AssignmentExpressionSyntax assignment when assignment.Left == n:
                    return assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ? "write" : "read/write";
                case PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression):
                    return "read/write";
                case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression):
                    return "read/write";
                case ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None):
                    return argument.RefKindKeyword.ValueText;
                case TypeOfExpressionSyntax:
                    return "typeof";
                case ArgumentSyntax { Parent: { Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "nameof" } } } } }:
                    return "nameof";
            }

            if (name.Ancestors().Any(x => x is UsingDirectiveSyntax)) return "using";
            if (parent is VariableDeclarationSyntax or ParameterSyntax or TypeArgumentListSyntax or MethodDeclarationSyntax or PropertyDeclarationSyntax
                or CastExpressionSyntax or ArrayTypeSyntax or NullableTypeSyntax or TypeConstraintSyntax or GenericNameSyntax or DeclarationExpressionSyntax
                or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression or (int)SyntaxKind.AsExpression } or DeclarationPatternSyntax or TypePatternSyntax)
            {
                return parent is BinaryExpressionSyntax binary && binary.Right != n ? "" : "type";
            }

            return "";
        }

        public static ReferenceHit Hit(SyntaxTree tree, int position, string kind, bool candidate)
        {
            var text = tree.GetText();
            var line = text.Lines.GetLineFromPosition(position);
            return new ReferenceHit(tree.FilePath, line.LineNumber + 1, position - line.Start + 1, line.ToString().Trim(), kind, candidate);
        }

        static string SimpleName(string query)
        {
            var (_, name) = CSharpStructure.SplitQuery(query);
            return name.Length > 0 ? name : query;
        }
    }
}
