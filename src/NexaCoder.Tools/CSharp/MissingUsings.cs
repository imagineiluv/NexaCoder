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
        /// <summary>Errors that a missing using directive can cause: an unknown type, an unknown method that may be an extension, a query without System.Linq.</summary>
        public static bool CanCause(Diagnostic error) => error.Id is "CS0246" or "CS0103" or "CS1061" or "CS1935";

        /// <summary>The namespaces that have a type, or an extension method for the object in front of it, that the unknown name of this error could mean.</summary>
        public static IReadOnlyList<string> Candidates(CSharpCompilation compilation, SyntaxNode node, Diagnostic error, CancellationToken token)
        {
            if (error.Id == "CS1935") return compilation.GetTypeByMetadataName("System.Linq.Enumerable") is null ? Array.Empty<string>() : new[] { "System.Linq" };
            if (error.Id == "CS1061") return Extensions(compilation, node, token);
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

        /// <summary>The namespaces with an extension method of the name that is called here, for the type it is called on.</summary>
        static IReadOnlyList<string> Extensions(CSharpCompilation compilation, SyntaxNode node, CancellationToken token)
        {
            if (node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().LastOrDefault() is not { Parent: { Parent: InvocationExpressionSyntax } called } name) return Array.Empty<string>();
            var on = called is MemberAccessExpressionSyntax access && access.Name == name ? access.Expression
                : called is MemberBindingExpressionSyntax ? called.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression : null;
            if (on is null || compilation.GetSemanticModel(node.SyntaxTree).GetTypeInfo(on, token).Type is not { TypeKind: not TypeKind.Error } receiver) return Array.Empty<string>();

            var wanted = name.Identifier.ValueText;
            var found = new SortedSet<string>(StringComparer.Ordinal);
            var pending = new Stack<INamespaceSymbol>(compilation.GlobalNamespace.GetNamespaceMembers());
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var space = pending.Pop();
                foreach (var inner in space.GetNamespaceMembers()) pending.Push(inner);
                if (space.GetTypeMembers().Where(t => t.MightContainExtensionMethods && compilation.IsSymbolAccessibleWithin(t, compilation.Assembly))
                    .SelectMany(t => t.GetMembers(wanted).OfType<IMethodSymbol>())
                    .Any(m => m.IsExtensionMethod && compilation.IsSymbolAccessibleWithin(m, compilation.Assembly) && m.ReduceExtensionMethod(receiver) is not null)) found.Add(space.ToDisplayString());
            }

            return found.ToList();
        }

        /// <summary>
        /// What the using directives of <paramref name="code"/> name ("System.Linq", "static System.Math") that <paramref name="text"/> has not.
        /// </summary>
        public static IReadOnlyList<string> NotIn(string text, string code)
        {
            static IEnumerable<string> Of(string source) => CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<UsingDirectiveSyntax>().Where(u => !u.ContainsDiagnostics && u.GlobalKeyword.IsKind(SyntaxKind.None))
                .Select(u => u.WithoutTrivia().ToString().Substring("using".Length).TrimEnd(';').Trim());

            if (!code.Contains("using ")) return Array.Empty<string>();
            return Of(code).Distinct(StringComparer.Ordinal).Except(Of(text), StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// The using directives that a change adds, when it adds nothing else and the file needs none of them: it has them already, or its code is in
        /// that namespace. Empty when the change does more, or adds one that may be needed.
        /// </summary>
        public static IReadOnlyList<string> Needless(string text, string updated)
        {
            var none = Array.Empty<string>();
            CompilationUnitSyntax before = CSharpStructure.Parse(text).GetCompilationUnitRoot(), after = CSharpStructure.Parse(updated).GetCompilationUnitRoot();
            if (after.Usings.Count <= before.Usings.Count || !SyntaxFactory.AreEquivalent(before.WithUsings(default), after.WithUsings(default), topLevel: false)) return none;
            static string Text(UsingDirectiveSyntax u) => u.WithoutTrivia().NormalizeWhitespace().ToString();
            var had = before.Usings.Select(Text).ToList();
            var added = after.Usings.ToList();
            foreach (var directive in had)
            {
                int at = added.FindIndex(u => Text(u) == directive);
                if (at < 0) return none; // it takes one away, too
                added.RemoveAt(at);
            }

            var spaces = before.Members.OfType<BaseNamespaceDeclarationSyntax>().Select(n => n.Name.ToString()).ToList();
            bool IsOwn(UsingDirectiveSyntax u) => u.Alias is null && u.StaticKeyword.IsKind(SyntaxKind.None) && spaces.Count == before.Members.Count && spaces.Count > 0 &&
                                                  spaces.All(s => s == NameOf(u) || s.StartsWith(NameOf(u) + ".", StringComparison.Ordinal));
            var seen = new HashSet<string>(had, StringComparer.Ordinal);
            return added.All(u => !seen.Add(Text(u)) || IsOwn(u)) ? added.Select(Text).Distinct(StringComparer.Ordinal).ToList() : none;
        }

        /// <summary>The text with these using directives added.</summary>
        public static string InsertAll(string text, IEnumerable<string> spaces) =>
            spaces.Aggregate(text, (now, space) => Insert(now, CSharpSyntaxTree.ParseText(now).GetCompilationUnitRoot(), space));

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
