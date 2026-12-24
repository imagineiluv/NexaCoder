using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    public sealed record CodeSymbol(
        string Kind,
        string Name,
        string Container,
        string Signature,
        int StartLine,
        int EndLine,
        int Depth,
        SyntaxNode Node)
    {
        public string QualifiedName => Container.Length == 0 ? Name : Container + "." + Name;

        public bool IsType => Kind is "class" or "struct" or "interface" or "record" or "record struct" or "enum" or "delegate" or "extension";
    }

    /// <summary>Syntax-only view of C# declarations (no compilation, so it works on any file in isolation).</summary>
    public static class CSharpStructure
    {
        public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.Parse);

        static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);

        /// <summary>Whether two texts are the same program: they differ at most in comments and layout.</summary>
        public static bool SameCode(string a, string b) => SyntaxFactory.AreEquivalent(Parse(a), Parse(b), topLevel: false);

        public static SyntaxTree Parse(string text) => CSharpSyntaxTree.ParseText(text, ParseOptions);

        /// <summary>
        /// The end of a file from the line that closes its last type: a new member goes in before it. With as many lines before
        /// it as an edit needs to name the place, for "}" alone is there more than once. Null when there is more than braces.
        /// </summary>
        public static (string Before, string End)? EndOfLastType(string text)
        {
            var type = Parse(text).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().LastOrDefault(t => t.Parent is not TypeDeclarationSyntax);
            if (type is null || type.CloseBraceToken.IsMissing || type.CloseBraceToken.SpanStart == 0) return null;
            var end = text.Substring(text.LastIndexOf('\n', type.CloseBraceToken.SpanStart - 1) + 1);
            if (!end.All(c => c == '}' || char.IsWhiteSpace(c))) return null;
            int start = text.Length - end.Length, from = start;
            for (int lines = 0; text.IndexOf(text.Substring(from), StringComparison.Ordinal) != from; lines++)
            {
                if (from == 0 || lines == 5) return null;
                from = from == 1 ? 0 : text.LastIndexOf('\n', from - 2) + 1;
            }

            return (text.Substring(from, start - from), end);
        }

        public static List<CodeSymbol> Collect(SyntaxTree tree)
        {
            var list = new List<CodeSymbol>();
            Visit(tree.GetCompilationUnitRoot().Members, "", 0, list);
            return list;
        }

        static void Visit(SyntaxList<MemberDeclarationSyntax> members, string container, int depth, List<CodeSymbol> list)
        {
            foreach (var member in members)
            {
                switch (member)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                    {
                        var name = ns.Name.ToString();
                        list.Add(Make("namespace", name, container, "namespace " + name, ns, depth));
                        Visit(ns.Members, Join(container, name), depth + 1, list);
                        break;
                    }

                    case TypeDeclarationSyntax type when type.GetType().Name == "ExtensionBlockDeclarationSyntax":
                    {
                        var sig = "extension" + type.ParameterList;
                        list.Add(Make("extension", "extension", container, sig, type, depth));
                        Visit(type.Members, container, depth + 1, list);
                        break;
                    }

                    case BaseTypeDeclarationSyntax type:
                    {
                        var kind = type switch
                        {
                            RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
                            ClassDeclarationSyntax => "class",
                            StructDeclarationSyntax => "struct",
                            InterfaceDeclarationSyntax => "interface",
                            EnumDeclarationSyntax => "enum",
                            _ => "type",
                        };
                        var typeParams = (type as TypeDeclarationSyntax)?.TypeParameterList?.ToString() ?? "";
                        var parameters = (type as TypeDeclarationSyntax)?.ParameterList?.ToString() ?? "";
                        var bases = type.BaseList is null ? "" : " " + type.BaseList;
                        var sig = $"{Modifiers(type.Modifiers)}{kind} {type.Identifier.Text}{typeParams}{parameters}{bases}";
                        list.Add(Make(kind, type.Identifier.Text, container, sig, type, depth));
                        if (type is TypeDeclarationSyntax withMembers)
                        {
                            Visit(withMembers.Members, Join(container, type.Identifier.Text), depth + 1, list);
                        }

                        break;
                    }

                    case DelegateDeclarationSyntax d:
                        list.Add(Make("delegate", d.Identifier.Text, container,
                            $"{Modifiers(d.Modifiers)}delegate {d.ReturnType} {d.Identifier}{d.TypeParameterList}{d.ParameterList}", d, depth));
                        break;

                    case MethodDeclarationSyntax m:
                        list.Add(Make("method", m.Identifier.Text, container,
                            $"{Modifiers(m.Modifiers)}{m.ReturnType} {m.Identifier}{m.TypeParameterList}{m.ParameterList}", m, depth));
                        break;

                    case ConstructorDeclarationSyntax c:
                        list.Add(Make("ctor", c.Identifier.Text, container, $"{Modifiers(c.Modifiers)}{c.Identifier}{c.ParameterList}", c, depth));
                        break;

                    case DestructorDeclarationSyntax d:
                        list.Add(Make("dtor", "~" + d.Identifier.Text, container, $"~{d.Identifier}()", d, depth));
                        break;

                    case PropertyDeclarationSyntax p:
                        list.Add(Make("property", p.Identifier.Text, container, $"{Modifiers(p.Modifiers)}{p.Type} {p.Identifier}", p, depth));
                        break;

                    case IndexerDeclarationSyntax ix:
                        list.Add(Make("indexer", "this", container, $"{Modifiers(ix.Modifiers)}{ix.Type} this{ix.ParameterList}", ix, depth));
                        break;

                    case EventDeclarationSyntax e:
                        list.Add(Make("event", e.Identifier.Text, container, $"{Modifiers(e.Modifiers)}event {e.Type} {e.Identifier}", e, depth));
                        break;

                    case EventFieldDeclarationSyntax ef:
                        foreach (var v in ef.Declaration.Variables)
                        {
                            list.Add(Make("event", v.Identifier.Text, container,
                                $"{Modifiers(ef.Modifiers)}event {ef.Declaration.Type} {v.Identifier}", ef, depth));
                        }

                        break;

                    case FieldDeclarationSyntax f:
                    {
                        var kind = f.Modifiers.Any(SyntaxKind.ConstKeyword) ? "const" : "field";
                        foreach (var v in f.Declaration.Variables)
                        {
                            list.Add(Make(kind, v.Identifier.Text, container, $"{Modifiers(f.Modifiers)}{f.Declaration.Type} {v.Identifier}", f, depth));
                        }

                        break;
                    }

                    case OperatorDeclarationSyntax o:
                        list.Add(Make("operator", "operator " + o.OperatorToken.Text, container,
                            $"{Modifiers(o.Modifiers)}{o.ReturnType} operator {o.OperatorToken.Text}{o.ParameterList}", o, depth));
                        break;

                    case ConversionOperatorDeclarationSyntax co:
                        list.Add(Make("operator", $"{co.ImplicitOrExplicitKeyword.Text} operator {co.Type}", container,
                            $"{Modifiers(co.Modifiers)}{co.ImplicitOrExplicitKeyword.Text} operator {co.Type}{co.ParameterList}", co, depth));
                        break;
                }
            }
        }

        /// <summary>
        /// Finds declarations by "Member", "Type.Member" or "Namespace.Type.Member" (parameter lists and generic
        /// arguments are ignored). Exact case wins over case-insensitive matches.
        /// </summary>
        public static List<CodeSymbol> FindSymbols(SyntaxTree tree, string query) => FindSymbols(Collect(tree), query);

        public static List<CodeSymbol> FindSymbols(IReadOnlyList<CodeSymbol> symbols, string query)
        {
            var (container, name) = SplitQuery(query);
            if (name.Length == 0) return new List<CodeSymbol>();

            List<CodeSymbol> Filter(StringComparison comparison) => symbols
                .Where(s => s.Kind != "namespace" && s.Name.Equals(name, comparison) && (container is null || ContainerMatches(s.Container, container, comparison)))
                .ToList();

            var matches = Filter(StringComparison.Ordinal);
            if (matches.Count == 0) matches = Filter(StringComparison.OrdinalIgnoreCase);

            // "Foo" matches both class Foo and its constructors: prefer the type.
            if (matches.Count > 1 && matches.Count(m => m.IsType) == 1 && matches.All(m => m.IsType || m.Kind is "ctor" or "dtor"))
            {
                matches = matches.Where(m => m.IsType).ToList();
            }

            return matches;
        }

        public static (string? Container, string Name) SplitQuery(string query)
        {
            var q = query.Trim();
            int paren = q.IndexOf('(');
            if (paren >= 0) q = q.Substring(0, paren);
            q = Regex.Replace(q, "<[^<>]*>", "");
            q = q.Replace("::", ".").Trim().Trim('.');
            int dot = q.LastIndexOf('.');
            return dot < 0 ? (null, q) : (q.Substring(0, dot), q.Substring((dot + 1)));
        }

        /// <summary>First line of the declaration including its leading comments and doc comments.</summary>
        public static int ExtendedStartLine(SyntaxNode node)
        {
            foreach (var trivia in node.GetLeadingTrivia())
            {
                if (IsComment(trivia)) return trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            }

            return node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        }

        /// <summary>Position where the declaration's /// doc comment starts, if it has one.</summary>
        public static int? DocCommentStart(SyntaxNode node)
        {
            foreach (var trivia in node.GetLeadingTrivia())
            {
                if (trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                {
                    return trivia.FullSpan.Start;
                }
            }

            return null;
        }

        /// <summary>Short list of declared names, for "symbol not found" messages.</summary>
        public static string Brief(IReadOnlyList<CodeSymbol> symbols, int max = 40)
        {
            var names = symbols.Where(s => s.Kind != "namespace").Select(s => s.QualifiedName).Distinct().ToList();
            var shown = string.Join(", ", names.Take(max));
            return names.Count > max ? shown + $", ... ({names.Count} total)" : shown;
        }

        static bool IsComment(SyntaxTrivia t) =>
            t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)
            || t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia);

        static bool ContainerMatches(string actual, string wanted, StringComparison comparison) =>
            actual.Equals(wanted, comparison) || actual.EndsWith("." + wanted, comparison);

        static CodeSymbol Make(string kind, string name, string container, string signature, SyntaxNode node, int depth)
        {
            var span = node.GetLocation().GetLineSpan();
            var sig = Whitespace.Replace(signature, " ").Trim();
            if (sig.Length > 200) sig = sig.Substring(0, 200) + "...";
            return new CodeSymbol(kind, name, container, sig, span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, depth, node);
        }

        static string Modifiers(SyntaxTokenList modifiers) => modifiers.Count == 0 ? "" : modifiers.ToString() + " ";

        static string Join(string container, string name) => container.Length == 0 ? name : container + "." + name;
    }
}
