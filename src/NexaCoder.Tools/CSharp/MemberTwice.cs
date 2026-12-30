using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Where the other one is when a member is declared twice, which the compiler does not say. An 8B model wrote a form with an empty InitializeComponent, then the
    /// real one into the designer file, read both files again and again and used up its time: "already defines a member called InitializeComponent" was all it was told.
    /// </summary>
    static class MemberTwice
    {
        /// <summary>CS0111 and CS0102: at the second declaration. CS0121: at a call, which could mean either.</summary>
        public static bool Explains(Diagnostic error) => error.Id is "CS0111" or "CS0102" or "CS0121";

        public static string? Hint(SemanticModel model, Diagnostic error, SyntaxNode node, string root, CancellationToken token)
        {
            if (error.Id == "CS0121")
            {
                var called = model.GetSymbolInfo(node, token).CandidateSymbols;
                return called.Length == 2 && IsSame(called[0], called[1]) ? Of(model, called[0], called[1], null, root, token) : null;
            }

            var mine = node.AncestorsAndSelf().Select(n => model.GetDeclaredSymbol(n, token)).FirstOrDefault(s => s is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol);
            var others = mine?.ContainingType?.GetMembers(mine.Name).Where(m => !SymbolEqualityComparer.Default.Equals(m, mine) && !m.IsImplicitlyDeclared && (error.Id == "CS0102" || IsSame(m, mine))).ToList();
            return others is { Count: 1 } ? Of(model, others[0], mine!, node, root, token) : null;
        }

        static bool IsSame(ISymbol one, ISymbol other) => one.Name == other.Name && SymbolEqualityComparer.Default.Equals(one.ContainingType, other.ContainingType) &&
            one is IMethodSymbol a && other is IMethodSymbol b && a.Arity == b.Arity && a.Parameters.Select(p => p.Type).SequenceEqual(b.Parameters.Select(p => p.Type), SymbolEqualityComparer.Default);

        /// <param name="at">The second declaration when the error is there; null for a call.</param>
        static string? Of(SemanticModel model, ISymbol first, ISymbol second, SyntaxNode? at, string root, CancellationToken token)
        {
            if (Code(first, token) is not { } one || Code(second, token) is not { } two) return null;
            var name = first is IMethodSymbol { MethodKind: MethodKind.Constructor } ? $"The constructor of {first.ContainingType.Name}" : first.Name;
            bool oneIsEmpty = IsEmpty(one), twoIsEmpty = IsEmpty(two);
            if (at is null)
            {
                var what = oneIsEmpty == twoIsEmpty ? "Take one of them out." : $"Take the one in {Place(model, oneIsEmpty ? one : two, root, token)} out: there is no code in it.";
                return $"{name} is declared twice: in {Place(model, one, root, token)}, and in {Place(model, two, root, token)}. {what}";
            }

            return $"{name} is also declared in {Place(model, one, root, token)}" +
                (oneIsEmpty && !twoIsEmpty ? ", with no code in it: take that one out there, and keep the one here."
                : twoIsEmpty && !oneIsEmpty ? ": take the one here out, there is no code in it."
                : ": keep one of them, and take the other out.");
        }

        static SyntaxNode? Code(ISymbol symbol, CancellationToken token) =>
            symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is { } node ? node.FirstAncestorOrSelf<MemberDeclarationSyntax>() ?? node : null;

        static bool IsEmpty(SyntaxNode node) => node is BaseMethodDeclarationSyntax { ExpressionBody: null, Body: { Statements: { Count: 0 } } };

        static string Place(SemanticModel model, SyntaxNode node, string root, CancellationToken token)
        {
            var span = node.SyntaxTree.GetLineSpan(node.Span, token);
            int from = span.StartLinePosition.Line + 1, to = span.EndLinePosition.Line + 1;
            return (node.SyntaxTree == model.SyntaxTree ? "" : PathUtil.Relative(root, node.SyntaxTree.FilePath) + ", ") + (from == to ? $"line {from}" : $"lines {from}-{to}") + (node.SyntaxTree == model.SyntaxTree ? " of this file" : "");
        }
    }
}
