using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>Finds the namespaces of types that code uses without their using directive, and puts the directives in.</summary>
    internal static class MissingUsings
    {
        /// <summary>The namespaces that have a type the unknown name of this error could mean.</summary>
        public static IReadOnlyList<string> Candidates(CSharpCompilation compilation, SyntaxNode node, Diagnostic error, CancellationToken token)
        {
            if (error.Id is not ("CS0246" or "CS0103") || node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().FirstOrDefault() is not { } name) return Array.Empty<string>();

            // An unknown name in an expression is a type only in front of a dot ("Path.Combine").
            if (error.Id == "CS0103" && !(name.Parent is MemberAccessExpressionSyntax access && access.Expression == name)) return Array.Empty<string>();
            if (name.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax) return Array.Empty<string>();

            var wanted = name.Identifier.ValueText;
            var attribute = name.Parent is AttributeSyntax ? wanted + "Attribute" : null;
            int arity = name is GenericNameSyntax generic ? generic.TypeArgumentList.Arguments.Count : 0;
            var found = new SortedSet<string>(StringComparer.Ordinal);
            var pending = new Stack<INamespaceSymbol>(compilation.GlobalNamespace.GetNamespaceMembers());
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var space = pending.Pop();
                foreach (var inner in space.GetNamespaceMembers()) pending.Push(inner);
                var types = space.GetTypeMembers(wanted, arity).Concat(attribute is null ? Enumerable.Empty<INamedTypeSymbol>() : space.GetTypeMembers(attribute, 0));
                if (types.Any(t => compilation.IsSymbolAccessibleWithin(t, compilation.Assembly))) found.Add(space.ToDisplayString());
            }

            return found.ToList();
        }

        /// <summary>The text with a using directive for <paramref name="space"/>, placed like the ones that are there.</summary>
        public static string Insert(string text, CompilationUnitSyntax root, string space)
        {
            var usings = root.Usings;
            if (usings.Count == 0 && root.Members.OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault() is { Usings: { Count: > 0 } inside }) usings = inside;
            var line = $"using {space};";
            var plain = usings.Where(u => u.Alias is null && u.StaticKeyword.IsKind(SyntaxKind.None) && u.GlobalKeyword.IsKind(SyntaxKind.None)).ToList();
            if (plain.Count > 0)
            {
                bool sorted = plain.Zip(plain.Skip(1), (a, b) => Compare(NameOf(a), NameOf(b)) <= 0).All(x => x);
                var next = sorted ? plain.FirstOrDefault(u => Compare(NameOf(u), space) > 0) : null;

                // Not before the first one: a file header may stand in front of it.
                if (next is not null && next != plain[0]) return AtLine(LineStart(text, next.SpanStart), Indent(text, next.SpanStart) + line + "\n");
                if (next is not null) return AtLine(next.SpanStart, line + "\n" + Indent(text, next.SpanStart));
                var last = plain[plain.Count - 1];
                return AtLine(last.Span.End, "\n" + Indent(text, last.SpanStart) + line);
            }

            if (usings.Count > 0) return AtLine(usings[0].SpanStart, line + "\n" + Indent(text, usings[0].SpanStart));
            if (root.Externs.Count > 0) return AtLine(root.Externs.Last().Span.End, "\n" + line);

            // Under a file header, but above the comment of the first type.
            var first = root.GetFirstToken(includeZeroWidth: true);
            var comment = first.LeadingTrivia.FirstOrDefault(t => t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia));
            return AtLine(LineStart(text, comment.IsKind(SyntaxKind.None) ? first.SpanStart : comment.FullSpan.Start), line + "\n\n");

            string AtLine(int position, string insert) => text.Insert(position, insert);
        }

        static string NameOf(UsingDirectiveSyntax directive) => directive.Name?.ToString() ?? "";

        /// <summary>System first, as Visual Studio sorts them.</summary>
        static int Compare(string a, string b)
        {
            bool systemA = a == "System" || a.StartsWith("System.", StringComparison.Ordinal), systemB = b == "System" || b.StartsWith("System.", StringComparison.Ordinal);
            return systemA == systemB ? string.Compare(a, b, StringComparison.OrdinalIgnoreCase) : systemA ? -1 : 1;
        }

        static int LineStart(string text, int position) => position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;

        static string Indent(string text, int position)
        {
            int start = LineStart(text, position);
            var before = text.Substring(start, position - start);
            return before.Trim().Length == 0 ? before : "";
        }
    }
}
