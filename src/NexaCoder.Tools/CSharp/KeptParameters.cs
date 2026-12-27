using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A parameter of the constructor that another method uses: "new Order(id, customer, ...)" in the click of a button, where id came with "OrderForm(string id, decimal unitPrice)".
    /// An 8B model left out the fields in four of the four saved runs of that task, and had no steps left when it saw why. There is one thing that can be meant.
    /// </summary>
    static class KeptParameters
    {
        /// <summary>
        /// The text with a field of the same name for each such parameter, and "this.id = id;" at the beginning of the constructor. Only for a class with one constructor, whose
        /// parts all are known, and names that are nothing else.
        /// </summary>
        /// <returns>The lines that were added, with their numbers in the new text.</returns>
        public static (string Text, IReadOnlyList<(int Line, string Name, string Code)> Added) Keep(SemanticModel model, string text, CancellationToken token)
        {
            var lines = new List<(int At, string Name, string Code)>();
            foreach (var type in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(type, token) is not INamedTypeSymbol symbol || Bases(symbol).Any(b => b.TypeKind == TypeKind.Error)) continue;
                var constructors = symbol.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
                if (constructors.Count != 1 || constructors[0].DeclaringSyntaxReferences[0].GetSyntax(token) is not ConstructorDeclarationSyntax { Body: { } body } made || made.Parent != type) continue;
                if (After(text, type.OpenBraceToken) is not { } top || After(text, body.OpenBraceToken) is not { } first) continue;

                string indent = Indent(text, made), inner = body.Statements.Count > 0 ? Indent(text, body.Statements[0]) : indent + "    ";
                if (indent.Trim().Length > 0 || inner.Trim().Length > 0) continue;
                var fields = new List<string>();
                foreach (var parameter in made.ParameterList.Parameters.Where(p => p.Type is not null && p.Modifiers.Count == 0))
                {
                    var name = parameter.Identifier.ValueText;
                    var uses = type.DescendantNodes().OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == name && n.FirstAncestorOrSelf<TypeDeclarationSyntax>() == type && IsUnknown(model, n, token)).ToList();
                    if (!uses.Any(u => !made.Span.Contains(u.Span)) || uses.Any(u => !made.Span.Contains(u.Span) && !IsInstance(u, type))) continue;

                    bool isWritten = uses.Any(u => !made.Span.Contains(u.Span) && IsWritten(u));
                    fields.Add(name);
                    lines.Add((top, name, $"{indent}private {(isWritten ? "" : "readonly ")}{parameter.Type} {parameter.Identifier.Text};"));
                    if (!body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } left && left.Name.Identifier.ValueText == name))
                    {
                        lines.Add((first, name, $"{inner}this.{parameter.Identifier.Text} = {parameter.Identifier.Text};"));
                    }
                }

                // One empty line between the fields and what follows, unless that is a field.
                if (fields.Count > 0 && type.Members.Count > 0 && type.Members[0] is not FieldDeclarationSyntax) lines.Add((top, "", ""));
            }

            if (lines.Count == 0) return (text, Array.Empty<(int, string, string)>());
            var done = new List<(int, string, string)>();
            var result = new StringBuilder();
            int from = 0;
            foreach (var (at, name, code) in lines.OrderBy(l => l.At)) // it keeps the order of those at one place
            {
                result.Append(text, from, at - from);
                from = at;
                done.Add((result.ToString().Count(c => c == '\n') + 1, name, code.Trim()));
                result.Append(code).Append('\n');
            }

            return (result.Append(text, from, text.Length - from).ToString(), done);
        }

        /// <summary>"id" or "this.id" that leads to nothing.</summary>
        static bool IsUnknown(SemanticModel model, IdentifierNameSyntax name, CancellationToken token)
        {
            var whole = name.Parent is MemberAccessExpressionSyntax member && member.Name == name ? member : (ExpressionSyntax)name;
            if (whole is MemberAccessExpressionSyntax { Expression: not ThisExpressionSyntax } || whole.Parent is NameColonSyntax or NameEqualsSyntax or QualifiedNameSyntax) return false;
            if (whole.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } set && set.Left == whole) return false; // new Order { id = 1 }
            var found = model.GetSymbolInfo(whole, token);
            return found.Symbol is null && found.CandidateSymbols.Length == 0;
        }

        /// <summary>In a method or an accessor that is not static: not where a field gets its first value.</summary>
        static bool IsInstance(SyntaxNode use, ClassDeclarationSyntax type)
        {
            if (use.Ancestors().TakeWhile(a => a != type).LastOrDefault() is not MemberDeclarationSyntax member || member.Modifiers.Any(SyntaxKind.StaticKeyword)) return false;
            if (use.Ancestors().OfType<LocalFunctionStatementSyntax>().Any(f => f.Modifiers.Any(SyntaxKind.StaticKeyword))) return false;
            return member is MethodDeclarationSyntax or OperatorDeclarationSyntax ||
                   member is BasePropertyDeclarationSyntax && use.Ancestors().TakeWhile(a => a != member).Any(a => a is AccessorDeclarationSyntax or ArrowExpressionClauseSyntax);
        }

        static bool IsWritten(IdentifierNameSyntax name)
        {
            var whole = name.Parent is MemberAccessExpressionSyntax member && member.Name == name ? member : (ExpressionSyntax)name;
            return whole.Parent switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left == whole,
                PrefixUnaryExpressionSyntax prefix => prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression),
                PostfixUnaryExpressionSyntax postfix => postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression),
                ArgumentSyntax argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None),
                _ => false,
            };
        }

        static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type)
        {
            for (var t = type; t is not null; t = t.BaseType) yield return t;
        }

        /// <summary>The start of the line after a brace that ends its line; null when more follows it there.</summary>
        static int? After(string text, SyntaxToken brace)
        {
            int end = brace.IsMissing ? -1 : text.IndexOf('\n', brace.Span.End);
            return end < 0 || text.Substring(brace.Span.End, end - brace.Span.End).Trim().Length > 0 ? null : end + 1;
        }

        static string Indent(string text, SyntaxNode node)
        {
            int line = text.LastIndexOf('\n', Math.Max(0, node.SpanStart - 1)) + 1;
            return text.Substring(line, node.SpanStart - line);
        }
    }
}
