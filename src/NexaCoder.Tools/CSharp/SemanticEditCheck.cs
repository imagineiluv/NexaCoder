using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using NexaCoder.Core.Files;
using NexaCoder.Core.Text;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Compiles the project in memory after an edit and reports the errors the edit added to that file, so a call to a
    /// member that does not exist comes back at once instead of with the build at the end of the turn. It says nothing
    /// when it cannot be sure: unresolved references, a file that already had many errors, generated code it cannot see.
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
        /// not tell. <paramref name="before"/> is the old text, null for a new file. Never throws: the edit is already done.
        /// </summary>
        public async Task<string?> RunAsync(string root, FileWalker walker, string file, string? before, CancellationToken cancellationToken)
        {
            if (_slowRuns >= MaxSlowRuns) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                var result = await _workspace.UseAsync(root, walker, snapshot => Check(snapshot, file, before), limit.Token).ConfigureAwait(false);
                _slowRuns = 0;
                return result;
            }
            catch (OperationCanceledException)
            {
                if (!cancellationToken.IsCancellationRequested) _slowRuns++;
                return null;
            }
            catch (Exception)
            {
                return null; // a problem of the check, not of the edit
            }
        }

        static string? Check(SemanticWorkspace.Snapshot snapshot, string file, string? before)
        {
            var token = snapshot.CancellationToken;
            var project = snapshot.ProjectsContaining(file).FirstOrDefault();
            if (project is null || !IsComplete(snapshot, project)) return null;

            var compilation = snapshot.Compile(project);
            var tree = compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file));
            if (tree is null) return null;

            var known = new Dictionary<string, int>(StringComparer.Ordinal);
            if (before is not null)
            {
                var oldTree = CSharpSyntaxTree.ParseText(SourceText.From(before), (CSharpParseOptions)tree.Options, file, token);
                var old = Errors(compilation.ReplaceSyntaxTree(tree, oldTree).GetSemanticModel(oldTree), token);
                if (old.Count > MaxErrorsBefore) return null;
                foreach (var d in old)
                {
                    known.TryGetValue(Key(d), out var n);
                    known[Key(d)] = n + 1;
                }
            }

            var model = compilation.GetSemanticModel(tree);
            var added = new List<Diagnostic>();
            foreach (var d in Errors(model, token))
            {
                if (known.TryGetValue(Key(d), out var n) && n > 0) known[Key(d)] = n - 1;
                else if (!MayBeGenerated(model, d, token)) added.Add(d);
            }

            if (added.Count == 0) return null;
            var lines = tree.GetText(token).Lines;
            var sb = new StringBuilder();
            foreach (var d in added.Take(MaxShown))
            {
                int line = d.Location.GetLineSpan().StartLinePosition.Line;
                sb.Append($"  line {line + 1}: {d.Id} {d.GetMessage()}\n");
                var code = lines[line].ToString().Trim();
                sb.Append("    > ").Append(code.Length > 160 ? code.Substring(0, 160) + "..." : code).Append('\n');
                if (Suggestion(model, d, token) is { } hint) sb.Append("    ").Append(hint).Append('\n');
            }

            if (added.Count > MaxShown) sb.Append($"  ... and {added.Count - MaxShown} more\n");
            return sb.ToString().TrimEnd();
        }

        /// <summary>Whether everything the project needs was found; otherwise every use of a missing package looks like an error.</summary>
        static bool IsComplete(SemanticWorkspace.Snapshot snapshot, ProjectInfo project)
        {
            var queue = new Queue<ProjectInfo>(new[] { project });
            var seen = new HashSet<string>(PathUtil.Comparer) { project.Path };
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                if (p.Problems.Count > 0) return false;
                foreach (var path in p.ProjectReferences)
                {
                    if (!seen.Add(path)) continue;
                    if (snapshot.Find(path) is not { } dependency) return false;
                    queue.Enqueue(dependency);
                }
            }

            return true;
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

        static string? Suggestion(SemanticModel model, Diagnostic d, CancellationToken token)
        {
            if (!IsMissingMember(d)) return null;
            var node = NodeAt(model, d, token);
            var name = node switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                SimpleNameSyntax s => s.Identifier.ValueText,
                _ => node.DescendantTokens().LastOrDefault(t => t.IsKind(SyntaxKind.IdentifierToken)).ValueText,
            };
            if (string.IsNullOrEmpty(name) || Receiver(node, model, token) is not { } receiver) return null;

            var members = model.LookupSymbols(d.Location.SourceSpan.Start, receiver, includeReducedExtensionMethods: true)
                .Where(m => m.CanBeReferencedByName).Select(m => m.Name).Distinct(StringComparer.Ordinal).ToList();
            var close = NameSimilarity.Closest(name!, members);
            if (close.Count > 0) return "Did you mean " + string.Join(", ", close) + "?";

            // Nothing similar: for a type of this repository its own members are the next best hint.
            var own = receiver.DeclaringSyntaxReferences.Length == 0 ? new List<string>() : receiver.GetMembers()
                .Where(m => m.CanBeReferencedByName && members.Contains(m.Name)).Select(m => m.Name).Distinct(StringComparer.Ordinal).ToList();
            return own.Count == 0 ? null : $"{receiver.Name} has: {string.Join(", ", own.Take(12))}{(own.Count > 12 ? ", ..." : "")}.";
        }
    }
}
