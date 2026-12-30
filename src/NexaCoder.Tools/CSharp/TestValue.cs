using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>A test with the value that one of its assertions expects taken out, to be worked out again (see ExpectedValue).</summary>
    internal static class TestValue
    {
        const int MaxCodeChars = 9000;
        const int MaxHelperChars = 3000;

        static readonly string[] Equalities = { "Equal", "AreEqual" };
        static readonly string[] Truths = { "True", "False", "IsTrue", "IsFalse" };

        /// <summary>The test around this line; null when the line asserts nothing, or expects something else than one plain value.</summary>
        /// <param name="code">The files it calls, as they were before the request.</param>
        public static HiddenValue? Hide(string text, int line, IReadOnlyList<string> code)
        {
            var root = CSharpStructure.Parse(text.Replace("\r\n", "\n")).GetRoot();
            var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => RelatedTests.IsTest(m) && On(m, line));
            if (method?.Parent is not TypeDeclarationSyntax type) return null;
            var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(c => On(c, line) && Asserts(c)).ToList();
            if (calls.Count != 1 || Asked(calls[0]) is not { } asked) return null;

            var shown = Plain(Alone(method, calls[0], asked).WithAttributeLists(default));
            var helpers = new StringBuilder();
            foreach (var member in type.Members)
            {
                if (member is BaseTypeDeclarationSyntax || member is MethodDeclarationSyntax m && RelatedTests.IsTest(m)) continue;
                var helper = Plain(member);
                if (helpers.Length + helper.Length <= MaxHelperChars) helpers.Append(helper).Append('\n');
            }

            var before = new StringBuilder();
            foreach (var file in code)
            {
                if (before.Length + file.Length <= MaxCodeChars) before.Append(file.Replace("\r\n", "\n").Trim('\n')).Append("\n\n");
            }

            var name = ((MemberAccessExpressionSyntax)calls[0].Expression).Name.Identifier.ValueText;
            var assertion = calls[0].ToString();
            bool truth = Truths.Contains(name);
            var other = name.EndsWith("True", StringComparison.Ordinal) ? name.Replace("True", "False") : name.Replace("False", "True");
            return new HiddenValue(shown, helpers.ToString(), before.ToString(), assertion, truth ? "" : calls[0].ArgumentList.Arguments[0].Expression.ToString(),
                truth ? "Assert." + other + assertion.Substring("Assert.".Length + name.Length) : "");
        }

        static bool On(SyntaxNode node, int line)
        {
            var span = node.SyntaxTree.GetLineSpan(node.Span);
            return span.StartLinePosition.Line + 1 <= line && line <= span.EndLinePosition.Line + 1;
        }

        static bool Asserts(InvocationExpressionSyntax call) =>
            call.Expression is MemberAccessExpressionSyntax { Name: IdentifierNameSyntax name, Expression: IdentifierNameSyntax { Identifier: { ValueText: "Assert" } } } &&
            (Equalities.Contains(name.Identifier.ValueText) || Truths.Contains(name.Identifier.ValueText));

        /// <summary>
        /// The test with the question as its only assertion, and without its name: both say what its writer took for right
        /// (Lowercase_id_does_not_reserve; a list with the three names next to the count 3), and the model believes it again.
        /// </summary>
        static MethodDeclarationSyntax Alone(MethodDeclarationSyntax method, InvocationExpressionSyntax call, InvocationExpressionSyntax asked)
        {
            var mark = new SyntaxAnnotation();
            var marked = method.ReplaceNode(call, asked.WithAdditionalAnnotations(mark)).WithIdentifier(SyntaxFactory.Identifier("Test"));
            var others = marked.DescendantNodes().OfType<ExpressionStatementSyntax>().Where(s => s.Parent is BlockSyntax && !s.GetAnnotatedNodes(mark).Any() &&
                s.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "Assert" } } } });
            return marked.RemoveNodes(others, SyntaxRemoveOptions.KeepNoTrivia)!;
        }

        /// <summary>The assertion as a question: Assert.Equal(???, what the test looks at).</summary>
        static InvocationExpressionSyntax? Asked(InvocationExpressionSyntax call)
        {
            var name = ((MemberAccessExpressionSyntax)call.Expression).Name.Identifier.ValueText;
            var arguments = call.ArgumentList.Arguments;
            bool truth = Truths.Contains(name);
            if (arguments.Count < (truth ? 1 : 2) || !truth && !IsPlain(arguments[0].Expression)) return null;

            // Not valid C#, and it is only shown: the name of an identifier may be any text.
            var hole = SyntaxFactory.Argument(SyntaxFactory.IdentifierName(ExpectedValue.Hole));
            var actual = SyntaxFactory.Argument((truth ? arguments[0] : arguments[1]).Expression.WithoutTrivia());
            return SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression("Assert.Equal"),
                SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(new[] { hole, actual }, new[] { SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space) }))).WithTriviaFrom(call);
        }

        /// <summary>A number, a text, true, null, or the value of an enum: what a person wrote down, not what code works out.</summary>
        static bool IsPlain(ExpressionSyntax expression) => expression switch
        {
            LiteralExpressionSyntax => true,
            PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax } p => p.IsKind(SyntaxKind.UnaryMinusExpression) || p.IsKind(SyntaxKind.UnaryPlusExpression),
            MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: { Length: > 0 } type } } } => char.IsUpper(type[0]),
            _ => false,
        };

        /// <summary>The code without comments, for next to a wrong value stands the wrong sum it came from, and without empty lines.</summary>
        static string Plain(MemberDeclarationSyntax member)
        {
            var bare = member.ReplaceTrivia(member.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)), (_, _) => default);
            return Regex.Replace(bare.ToFullString(), @"[ \t]+(?=\n)|\n[ \t]*(?=\n)", "").Trim('\n') + "\n";
        }
    }
}
