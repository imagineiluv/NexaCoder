using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What the statements of a file do to other files without naming them: the members of other objects they set, and the
    /// objects they make only to hand them on, as an event does. By syntax alone, so it is there as soon as the file is parsed.
    /// </summary>
    internal sealed class CodeLinks
    {
        public static readonly CodeLinks None = new(Array.Empty<Link>(), Array.Empty<Link>());

        CodeLinks(IReadOnlyList<Link> sets, IReadOnlyList<Link> sends)
        {
            Sets = sets;
            Sends = sends;
        }

        /// <param name="Name">The member that is set, or the type that is made.</param>
        /// <param name="Member">Where: "Type.Method".</param>
        /// <param name="To">The method it is handed to, by its name.</param>
        public sealed record Link(string Name, string Member, int Line, string? To = null);

        /// <summary>order.Status = ..., customer.Outstanding -= ...; not object initializers.</summary>
        public IReadOnlyList<Link> Sets { get; }

        /// <summary>Publish(new OrderPlaced(...)); not new Order(new Customer(...)), which says itself where the customer goes.</summary>
        public IReadOnlyList<Link> Sends { get; }

        public static CodeLinks Collect(SyntaxNode root)
        {
            var sets = new List<Link>();
            var sends = new List<Link>();
            foreach (var node in root.DescendantNodes())
            {
                var set = node switch
                {
                    AssignmentExpressionSyntax a => a.Left as MemberAccessExpressionSyntax,
                    PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression) => p.Operand as MemberAccessExpressionSyntax,
                    PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression) => p.Operand as MemberAccessExpressionSyntax,
                    _ => null,
                };
                if (set is not null) sets.Add(new Link(set.Name.Identifier.ValueText, MemberOf(node), Line(node)));
                if (node is ObjectCreationExpressionSyntax { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } } } made && NameOf(made.Type) is { } type)
                {
                    sends.Add(new Link(type, MemberOf(node), Line(node), CalledBy(call)));
                }
            }

            return sets.Count + sends.Count == 0 ? None : new CodeLinks(sets, sends);
        }

        static string? CalledBy(InvocationExpressionSyntax call) => call.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => null,
        };

        static string? NameOf(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax q => NameOf(q.Right),
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => null,
        };

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        static string MemberOf(SyntaxNode node)
        {
            var type = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
            var member = node.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault() switch
            {
                MethodDeclarationSyntax m => m.Identifier.ValueText,
                PropertyDeclarationSyntax p => p.Identifier.ValueText,
                ConstructorDeclarationSyntax => "constructor",
                _ => null,
            };
            return type is null ? member ?? "top-level code" : member is null ? type : type + "." + member;
        }
    }
}
