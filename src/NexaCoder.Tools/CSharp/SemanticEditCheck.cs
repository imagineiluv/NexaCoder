using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.Operations;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Compiles the project in memory after an edit and reports the errors the edit added to that file, so a call to a
    /// member that does not exist comes back at once instead of with the build at the end of the turn. Incomplete project context is reported separately from confirmed edit errors.
    /// </summary>
    public sealed class SemanticEditCheck
    {
        const int MaxShown = 5;
        const int MaxErrorsBefore = 10;
        const int MaxSlowRuns = 2;

        readonly SemanticWorkspace _workspace;
        int _slowRuns;

        public SemanticEditCheck(SemanticWorkspace workspace) => _workspace = workspace;

        /// <summary>A check that takes longer is given up; after two of them the check stays off for the session.</summary>
        public TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>
        /// The new errors of a file just written, as text for the model, or null when there are none or the check could
        /// not tell. <paramref name="before"/> is the old text, null for a new file. Use AnalyzeAsync to distinguish incomplete evidence.
        /// </summary>
        /// <param name="updated">The new text when it is not written yet; null: the file has it.</param>
        public async Task<string?> RunAsync(string root, FileWalker walker, string file, string? before, CancellationToken cancellationToken, string? updated = null)
            => (await AnalyzeAsync(root, walker, file, before, cancellationToken, updated).ConfigureAwait(false)).Errors;

        public sealed record Result(string? Errors, string? Incomplete, bool StateAssignmentError = false)
        {
            // A synthetic loose-file workspace can support text-location voting, not a compile verdict.
            public bool LooseSourceOnly { get; init; }
        }

        /// <summary>Preserves the distinction between no new errors found and a check that could not be completed.</summary>
        public async Task<Result> AnalyzeAsync(string root, FileWalker walker, string file, string? before, CancellationToken cancellationToken, string? updated = null, Func<string, bool>? canReadSource = null)
        {
            if (_slowRuns >= MaxSlowRuns) return new Result(null, "the semantic check is suspended after repeated timeouts");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                var result = await _workspace.UseAsync(root, walker, snapshot => Check(snapshot, root, file, before, updated, canReadSource), limit.Token).ConfigureAwait(false);
                _slowRuns = 0;
                return result;
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowRuns++;
                return new Result(null, "the semantic check timed out");
            }
            catch (Exception)
            {
                return new Result(null, "the in-memory compilation could not be evaluated");
            }
        }

        /// <summary>
        /// The new text of a file that is about to be written, with the using directives it lacks: those of types that only one
        /// namespace has, and that make no new error. Never throws; when it cannot tell, the text stays as it is.
        /// </summary>
        public async Task<(string Text, IReadOnlyList<string> Added)> AddUsingsAsync(string root, FileWalker walker, string file, string? before, string updated, CancellationToken cancellationToken)
        {
            var none = (updated, (IReadOnlyList<string>)Array.Empty<string>());
            if (_slowRuns >= MaxSlowRuns) return none;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, snapshot => AddUsings(snapshot, file, before, updated), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowRuns++;
                return none;
            }
            catch (Exception)
            {
                return none;
            }
        }

        static (string, IReadOnlyList<string>) AddUsings(SemanticWorkspace.Snapshot snapshot, string file, string? before, string updated)
        {
            const int MaxAdded = 5;
            var added = new List<string>();
            var token = snapshot.CancellationToken;

            // A new file is in no project yet: the nearest one above it.
            var projects = snapshot.ProjectsContaining(file);
            // A namespace that works in one project may be unavailable or ambiguous in another linked-file context.
            if (projects.Count > 1) return (updated, added);
            var project = projects.FirstOrDefault()
                ?? snapshot.Projects.Where(p => PathUtil.IsUnder(p.Directory, file)).OrderByDescending(p => p.Directory.Length).FirstOrDefault();
            if (project is null || !IsComplete(snapshot, project)) return (updated, added);
            var compilation = snapshot.Compile(project);
            if (compilation.SyntaxTrees.FirstOrDefault() is not { } sample) return (updated, added);
            var options = (CSharpParseOptions)sample.Options;
            if (compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file)) is { } old) compilation = compilation.RemoveSyntaxTrees(old);

            List<Diagnostic> ErrorsOf(string text, out SyntaxTree tree, out CSharpCompilation with)
            {
                tree = CSharpSyntaxTree.ParseText(SourceText.From(text), options, file, token);
                with = compilation.AddSyntaxTrees(tree);
                return Errors(with.GetSemanticModel(tree), token);
            }

            var known = new HashSet<string>(before is null ? Enumerable.Empty<string>() : ErrorsOf(before, out _, out _).Select(Key), StringComparer.Ordinal);
            var errors = ErrorsOf(updated, out var now, out var compiled);
            var tried = new HashSet<string>(StringComparer.Ordinal);
            while (added.Count < MaxAdded)
            {
                token.ThrowIfCancellationRequested();
                var root = now.GetRoot(token);
                string? space = null;
                foreach (var error in errors.Where(e => MissingUsings.CanCause(e) && !known.Contains(Key(e))))
                {
                    if (!tried.Add(Key(error))) continue;
                    var spaces = MissingUsings.Candidates(compiled, root.FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true), error, token);
                    if (spaces.Count != 1) continue;
                    space = spaces[0];
                    break;
                }

                if (space is null) break;
                var text = MissingUsings.Insert(updated, (CompilationUnitSyntax)root, space);
                var left = ErrorsOf(text, out var tree, out var with);
                var had = new HashSet<string>(errors.Select(Key), StringComparer.Ordinal);

                // Knowing the type may show a wrong use of it, which is the model's error; an ambiguous name is ours.
                if (left.Any(e => e.Id is "CS0104" or "CS0121" or "CS1022" or "CS1529" && !had.Contains(Key(e)))) continue;
                (updated, errors, now, compiled) = (text, left, tree, with);
                added.Add(space);
            }

            return (updated, added);
        }

        static Result Check(SemanticWorkspace.Snapshot snapshot, string root, string file, string? before, string? updated, Func<string, bool>? canReadSource)
        {
            var projects = snapshot.ProjectsContaining(file);
            if (projects.Count == 0 && before is null && updated is not null)
            {
                var owners = snapshot.Projects.Where(p => p.SdkStyle && PathUtil.IsUnder(p.Directory, file)).OrderByDescending(p => p.Directory.Length).ToList();
                if (owners.Count == 1) projects = new[] { owners[0] };
            }
            if (projects.Count == 0) return new Result(null, "no project compiling this file was found");

            var errors = new List<string>();
            bool stateAssignmentError = false;
            var incomplete = new List<string>();
            foreach (var project in projects)
            {
                snapshot.CancellationToken.ThrowIfCancellationRequested();
                var name = PathUtil.Relative(root, project.Path);
                if (IncompleteReason(snapshot, project) is { } why)
                {
                    incomplete.Add(name + ": " + why);
                    continue;
                }

                var result = CheckProject(snapshot, project, root, file, before, updated, canReadSource);
                stateAssignmentError |= result.StateAssignmentError;
                if (result.Errors is not null) errors.Add((projects.Count > 1 ? "Project " + name + ":\n" : "") + result.Errors);
                if (result.Incomplete is not null) incomplete.Add(name + ": " + result.Incomplete);
            }

            return new Result(errors.Count == 0 ? null : string.Join("\n", errors), incomplete.Count == 0 ? null : string.Join("; ", incomplete), stateAssignmentError)
            {
                LooseSourceOnly = projects.Count == 1 && PathUtil.Comparer.Equals(projects[0].Path, Path.Combine(root, SemanticWorkspace.LooseFilesProject))
            };
        }

        static Result CheckProject(SemanticWorkspace.Snapshot snapshot, ProjectInfo project, string root, string file, string? before, string? updated, Func<string, bool>? canReadSource)
        {
            var token = snapshot.CancellationToken;
            var compilation = snapshot.Compile(project);
            var tree = compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file));
            if (tree is null && before is null && updated is not null && compilation.SyntaxTrees.FirstOrDefault() is { } sample)
            {
                tree = CSharpSyntaxTree.ParseText(SourceText.From(updated), (CSharpParseOptions)sample.Options, file, token);
                compilation = compilation.AddSyntaxTrees(tree);
                updated = null;
            }
            if (tree is null) return new Result(null, "the source file was missing from the in-memory compilation");
            if (updated is not null)
            {
                var newTree = CSharpSyntaxTree.ParseText(SourceText.From(updated), (CSharpParseOptions)tree.Options, file, token);
                compilation = compilation.ReplaceSyntaxTree(tree, newTree);
                tree = newTree;
            }

            var known = new Dictionary<string, int>(StringComparer.Ordinal);
            if (before is not null)
            {
                var oldTree = CSharpSyntaxTree.ParseText(SourceText.From(before), (CSharpParseOptions)tree.Options, file, token);
                var old = Errors(compilation.ReplaceSyntaxTree(tree, oldTree).GetSemanticModel(oldTree), token);
                if (old.Count > MaxErrorsBefore) return new Result(null, "the previous source has too many compilation errors for a reliable comparison");
                foreach (var d in old)
                {
                    known.TryGetValue(Key(d), out var n);
                    known[Key(d)] = n + 1;
                }
            }

            var model = compilation.GetSemanticModel(tree);
            var added = new List<Diagnostic>();
            bool generated = false;
            foreach (var d in Errors(model, token))
            {
                if (known.TryGetValue(Key(d), out var n) && n > 0) known[Key(d)] = n - 1;
                else if (!MayBeGenerated(model, d, token)) added.Add(d);
                else generated = true;
            }

            var unknown = generated ? "a newly referenced member may be supplied by generated code not available to this check" : null;
            if (added.Count == 0) return new Result(null, unknown);
            var twice = added.Where(d => d.Id == "CS0101").Select(d => NodeAt(model, d, token).FirstAncestorOrSelf<BaseTypeDeclarationSyntax>()).Where(t => t is not null).ToList();
            added.RemoveAll(d => d.Id is "CS0102" or "CS0111" or "CS0229" && twice.Any(t => t!.Span.Contains(d.Location.SourceSpan))); // they go with it
            var lines = tree.GetText(token).Lines;
            var sb = new StringBuilder();
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in added.Take(MaxShown))
            {
                int line = d.Location.GetLineSpan().StartLinePosition.Line;
                sb.Append($"  line {line + 1}: {d.Id} {d.GetMessage()}\n");
                var code = lines[line].ToString().Trim();
                sb.Append("    > ").Append(code.Length > 160 ? code.Substring(0, 160) + "..." : code).Append('\n');
                if ((d.Id == "CS0101" ? DeclaredTwice(model, d, root, token) : Suggestion(model, d, listed, token, canReadSource)) is { } hint) sb.Append("    ").Append(hint).Append('\n');
            }

            if (added.Count > MaxShown) sb.Append($"  ... and {added.Count - MaxShown} more\n");
            return new Result(sb.ToString().TrimEnd(), unknown, added.Any(d => d.Id is "CS0200" or "CS0272" or "CS8852"));
        }

        /// <summary>Whether everything the project needs was found; otherwise every use of a missing package looks like an error.</summary>
        static bool IsComplete(SemanticWorkspace.Snapshot snapshot, ProjectInfo project) => IncompleteReason(snapshot, project) is null;

        static string? IncompleteReason(SemanticWorkspace.Snapshot snapshot, ProjectInfo project)
        {
            var queue = new Queue<ProjectInfo>(new[] { project });
            var seen = new HashSet<string>(PathUtil.Comparer) { project.Path };
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                if (p.Problems.Count > 0) return p.Name + ": " + string.Join("; ", p.Problems.Take(3));
                if (p.MultipleTargets) return p.Name + ": multiple target frameworks are configured; the in-memory check evaluates only one target";
                foreach (var path in p.ProjectReferences)
                {
                    if (!seen.Add(path)) continue;
                    if (snapshot.Find(path) is not { } dependency) return "project reference not found: " + Path.GetFileName(path);
                    queue.Enqueue(dependency);
                }
            }

            return null;
        }

        static List<Diagnostic> Errors(SemanticModel model, CancellationToken token) =>
            model.GetDiagnostics(null, token).Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.IsInSource).OrderBy(d => d.Location.SourceSpan.Start).ToList();

        static string Key(Diagnostic d) => d.Id + "|" + d.GetMessage();

        static bool IsMissingMember(Diagnostic d) => d.Id is "CS1061" or "CS0117";

        /// <summary>
        /// A name missing from a partial type of which only one part is in the project: the other part comes from XAML or a
        /// source generator, which the in-memory compilation does not run.
        /// </summary>
        static bool MayBeGenerated(SemanticModel model, Diagnostic d, CancellationToken token)
        {
            if (!IsMissingMember(d) && d.Id is not ("CS0103" or "CS8795" or "CS0535")) return false;
            var node = NodeAt(model, d, token);
            var type = IsMissingMember(d) ? Receiver(node, model, token) as INamedTypeSymbol : null;
            type ??= node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Select(t => model.GetDeclaredSymbol(t, token)).FirstOrDefault(t => t is not null);
            for (; type is not null; type = type.BaseType)
            {
                var parts = type.DeclaringSyntaxReferences;
                if (parts.Length == 1 && parts[0].GetSyntax(token) is TypeDeclarationSyntax part && part.Modifiers.Any(SyntaxKind.PartialKeyword)) return true;
            }

            return false;
        }

        static SyntaxNode NodeAt(SemanticModel model, Diagnostic d, CancellationToken token) =>
            model.SyntaxTree.GetRoot(token).FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true);

        /// <summary>The type whose member was not found: of the expression before the dot, or the type named there.</summary>
        static ITypeSymbol? Receiver(SyntaxNode node, SemanticModel model, CancellationToken token)
        {
            var expression = node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault(m => m.Name.Span.Contains(node.Span))?.Expression;
            if (expression is null && node.AncestorsAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault() is { } binding)
            {
                expression = binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression;
            }

            // new Order { Totl = 1 }
            if (expression is null) expression = node.AncestorsAndSelf().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault();
            if (expression is null) return null;
            return model.GetSymbolInfo(expression, token).Symbol as INamedTypeSymbol ?? model.GetTypeInfo(expression, token).Type;
        }

        /// <summary>Where else the type is declared: the message of the compiler does not say it.</summary>
        static string? DeclaredTwice(SemanticModel model, Diagnostic d, string root, CancellationToken token)
        {
            if (NodeAt(model, d, token).FirstAncestorOrSelf<BaseTypeDeclarationSyntax>() is not { } type || model.GetDeclaredSymbol(type, token) is not { } symbol) return null;
            if (symbol.DeclaringSyntaxReferences.FirstOrDefault(r => r.SyntaxTree != model.SyntaxTree) is not { } other) return null;
            var span = other.SyntaxTree.GetLineSpan(other.Span, token);
            var display = PathUtil.Relative(root, other.SyntaxTree.FilePath);
            return $"{symbol.Name} is also declared in {display}, lines {span.StartLinePosition.Line + 1}-{span.EndLinePosition.Line + 1}. If it was moved here, {MovedTypes.HowToDelete(symbol.Name, display)}. If they are two different types, rename the new one.";
        }

        // Source-grounded API candidates; no claim that a method sets any particular value.
        internal static string StateMutators(SemanticModel model, IPropertySymbol property, CancellationToken token, Func<string, bool>? canReadSource = null)
        {
            var compilations = new[] { model.Compilation }.Concat(model.Compilation.References.OfType<CompilationReference>().Select(r => r.Compilation));
            var hints = new List<string>();
            foreach (var compilation in compilations.Take(8))
            {
                foreach (var tree in compilation.SyntaxTrees.Take(100))
                {
                    if (tree != model.SyntaxTree && (canReadSource is null || !canReadSource(tree.FilePath))) continue;
                    token.ThrowIfCancellationRequested();
                    var semantic = compilation.GetSemanticModel(tree);
                    foreach (var assignment in tree.GetRoot(token).DescendantNodes().OfType<AssignmentExpressionSyntax>())
                    {
                        var target = semantic.GetSymbolInfo(assignment.Left, token).Symbol as IPropertySymbol;
                        if (target is null || target.ToDisplayString() != property.ToDisplayString() ||
                            !target.ContainingAssembly.Identity.Equals(property.ContainingAssembly.Identity)) continue;
                        var declaration = assignment.FirstAncestorOrSelf<MethodDeclarationSyntax>() as SyntaxNode ?? assignment.FirstAncestorOrSelf<ConstructorDeclarationSyntax>();
                        if (declaration is null || semantic.GetDeclaredSymbol(declaration, token) is not IMethodSymbol method ||
                            method.DeclaredAccessibility != Accessibility.Public || method.ContainingType.DeclaredAccessibility != Accessibility.Public) continue;
                        var hint = method.ToDisplayString() + " (" + Path.GetFileName(tree.FilePath) + ":" +
                            (declaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1) + ")";
                        if (!hints.Contains(hint)) hints.Add(hint);
                        if (hints.Count == 3) return "Existing public methods assigning this property (inspect their contract): " + string.Join("; ", hints) + ".";
                    }
                }
            }
            return hints.Count == 0 ? "No direct public assigning method was found in the bounded source scan; inspect constructors and callers." :
                "Existing public methods assigning this property (inspect their contract): " + string.Join("; ", hints) + ".";
        }

        static string? Suggestion(SemanticModel model, Diagnostic d, ISet<string> listed, CancellationToken token, Func<string, bool>? canReadSource)
        {
            var node = NodeAt(model, d, token);
            if (d.Id is "CS0200" or "CS0272" or "CS8852")
            {
                var access = node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault();
                var symbol = model.GetSymbolInfo(access ?? node, token);
                var property = symbol.Symbol as IPropertySymbol ?? symbol.CandidateSymbols.OfType<IPropertySymbol>().FirstOrDefault();
                if (property is not null)
                {
                    var declaration = property.DeclaringSyntaxReferences.FirstOrDefault();
                    var location = declaration is null ? property.ContainingType.Name : Path.GetFileName(declaration.SyntaxTree.FilePath) + ", line " +
                        (declaration.SyntaxTree.GetLineSpan(declaration.Span, token).StartLinePosition.Line + 1);
                    return property.ToDisplayString() + " is declared at " + location +
                        ". Use an existing constructor or domain method to establish the value. " +
                        StateMutators(model, property, token, canReadSource) + " Do not make the setter public merely to satisfy this edit.";
                }

                return "Use an existing constructor or domain method to establish the value. Do not make the setter public merely to satisfy this edit.";
            }
            if (MissingUsings.CanCause(d) && MissingUsings.Candidates((CSharpCompilation)model.Compilation, node, d, token) is { Count: > 0 } spaces)
            {
                return $"{(d.Id is "CS1061" or "CS1935" ? "An extension method" : "A type")} of that name is in {string.Join(", ", spaces.Take(5))}: add the using directive you mean.";
            }

            if (!IsMissingMember(d)) return null;
            var name = node switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                SimpleNameSyntax s => s.Identifier.ValueText,
                _ => node.DescendantTokens().LastOrDefault(t => t.IsKind(SyntaxKind.IdentifierToken)).ValueText,
            };
            if (string.IsNullOrEmpty(name) || Receiver(node, model, token) is not { } receiver) return null;
            if (AfterSelect(node, name!, receiver, model, token) is { } selected) return selected;

            var members = model.LookupSymbols(d.Location.SourceSpan.Start, receiver, includeReducedExtensionMethods: true)
                .Where(m => m.CanBeReferencedByName).Select(m => m.Name).Distinct(StringComparer.Ordinal).ToList();
            var close = NameSimilarity.Closest(name!, members);
            var hint = close.Count > 0 ? "Did you mean " + string.Join(", ", close) + "?" : null;

            // A similar name is often not the member that does what was meant: GetByCustomerId is like Get, but Unpaid(customerId) was
            // there. So for a type of this repository what it has is always said, once.
            var own = listed.Add(receiver.ToDisplayString()) ? OwnMembers(receiver, members) : new List<string>();
            if (own.Count == 0) return hint;
            var file = receiver.DeclaringSyntaxReferences[0].SyntaxTree.FilePath;
            var list = new StringBuilder($"{receiver.Name} ({Path.GetFileName(file)}) has: ");
            int shown = 0;
            foreach (var member in own)
            {
                if (shown == MaxMembers || (shown > 0 && list.Length + member.Length > MaxMemberChars)) break;
                list.Append(shown++ == 0 ? "" : "; ").Append(member);
            }

            list.Append(shown < own.Count ? "; ..." : ".");
            return hint is null ? list.ToString() : hint + " " + list;
        }

        // They give the elements on as they are.
        static readonly HashSet<string> KeepElements = new(StringComparer.Ordinal)
        {
            "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Distinct", "Skip", "SkipWhile", "Take", "TakeWhile", "Reverse",
            "ToList", "ToArray", "AsEnumerable", "AsQueryable", "Concat", "Union", "Except", "Intersect",
        };

        /// <summary>
        /// "pair.Key" in _stock.Select(pair => pair.Key).OrderBy(pair => pair.Key): the second pair is the key already. The compiler
        /// says only that string has no Key; a small model took that for a mistake of the compiler.
        /// </summary>
        static string? AfterSelect(SyntaxNode node, string name, ITypeSymbol type, SemanticModel model, CancellationToken token)
        {
            if (node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault(m => m.Name.Span.Contains(node.Span))?.Expression is not IdentifierNameSyntax used ||
                model.GetSymbolInfo(used, token).Symbol is not IParameterSymbol { DeclaringSyntaxReferences: { Length: 1 } declared } ||
                declared[0].GetSyntax(token).FirstAncestorOrSelf<LambdaExpressionSyntax>() is not { Parent: ArgumentSyntax { Parent: { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } } } })
            {
                return null;
            }

            var source = call.Expression;
            while (source is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax before } earlier)
            {
                if (before.Name.Identifier.ValueText == "Select" && earlier.ArgumentList.Arguments.Count == 1 && earlier.ArgumentList.Arguments[0].Expression is LambdaExpressionSyntax lambda)
                {
                    var element = used.Identifier.ValueText;
                    var select = $".Select({string.Join(" ", lambda.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))})";
                    if (select.Length > 100) select = "the .Select(...)";
                    return $"{element} is a {type.ToMinimalDisplayString(model, used.SpanStart)} here: {select} before it gives that. " +
                           (lambda.Body is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } taken && taken.Name.Identifier.ValueText == name
                               ? $"It is the {name} already: write {element} instead of {element}.{name}."
                               : $"Put .{call.Name.Identifier.ValueText}(...) before the .Select, or use {element} as it is now.");
                }

                if (!KeepElements.Contains(before.Name.Identifier.ValueText)) return null;
                source = before.Expression;
            }

            return null;
        }

        const int MaxMembers = 16;
        const int MaxMemberChars = 700;

        static readonly SymbolDisplayFormat MemberFormat = new(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions: SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters,
            parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        /// <summary>The members of a type of this repository with their types, its own first, then those of its base types that are of this repository too.</summary>
        static List<string> OwnMembers(ITypeSymbol type, ICollection<string> usable)
        {
            var found = new List<string>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (ITypeSymbol? t = type; t is not null && t.DeclaringSyntaxReferences.Length > 0; t = t.BaseType)
            {
                foreach (var m in t.GetMembers().Where(m => m.CanBeReferencedByName && !m.IsImplicitlyDeclared && m is not ITypeSymbol && usable.Contains(m.Name)))
                {
                    var text = m.ToDisplayString(MemberFormat);
                    if (names.Add(text)) found.Add(text);
                }
            }

            return found;
        }
    }
}
