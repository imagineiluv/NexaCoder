using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;
using NexaCoder.Core.Text;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What to do about a name or a "throw;" that is not known where it stands. Asked for a helper that tries again, an 8B model wrote "throw;" after the
    /// loop, then "throw ex;", then "throw new Exception();", and went round in these until its steps were used up: the message of the compiler says
    /// where a thing is wrong, not that the exception has to be kept in a variable.
    /// </summary>
    static class ScopeHints
    {
        public static string? Hint(SemanticModel model, Diagnostic error, SyntaxNode node, string root, CancellationToken token) => error.Id switch
        {
            "CS0156" => Rethrow(model, node, token),
            "CS0103" => Elsewhere(model, node, token),
            "CS0246" => Nowhere(model, node, root, token),
            "CS1729" => WhoSets.Constructors(model, node, token),
            "CS0122" => WhoSets.Reach(model, node, token),
            _ when EveryPath.Explains(error.Id) => EveryPath.Hint(model, node),
            _ when WhatItTakes.Explains(error.Id) => WhatItTakes.Hint(model, error.Id, node, token),
            _ => null,
        };

        /// <summary>"throw;" outside of a catch clause, in a method that has one.</summary>
        static string? Rethrow(SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            const string Only = "throw; works only inside of a catch clause.";
            var body = node.AncestorsAndSelf().FirstOrDefault(n => n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);
            if (body?.DescendantNodes().OfType<CatchClauseSyntax>().LastOrDefault(c => c.SpanStart < node.SpanStart) is not { } clause) return Only + " Throw a new exception here, or move it into the catch clause.";
            var type = clause.Declaration?.Type.ToString() ?? "Exception";
            var caught = clause.Declaration is { Identifier: { ValueText: { Length: > 0 } name } } ? name : "ex";
            var last = Free("last", body);
            var nullable = (model.GetNullableContext(node.SpanStart) & NullableContext.AnnotationsEnabled) != 0 ? "?" : "";
            var outer = clause.Ancestors().TakeWhile(a => a != body).OfType<StatementSyntax>().LastOrDefault(s => s is not BlockSyntax && !s.Span.Contains(node.Span));
            var before = outer is null ? "the try" : $"line {Line(outer)}";
            return $"{Only} To throw here what was caught, keep it: {type}{nullable} {last} = null; before {before}, {last} = {caught}; in the catch clause of line {Line(clause)}, and throw {last}{(nullable.Length > 0 ? "!" : "")}; here.";
        }

        /// <summary>A variable that is declared in another block of the same method.</summary>
        static string? Elsewhere(SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            if (node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().FirstOrDefault() is not { } used) return null;
            var name = used.Identifier.ValueText;
            var member = used.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault(m => m is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax);
            if (member is null) return null;
            var declared = member.DescendantNodes().FirstOrDefault(n => n switch
            {
                CatchDeclarationSyntax c => c.Identifier.ValueText == name,
                VariableDeclaratorSyntax v => v.Identifier.ValueText == name,
                ForEachStatementSyntax f => f.Identifier.ValueText == name,
                SingleVariableDesignationSyntax d => d.Identifier.ValueText == name,
                _ => false,
            });
            if (declared is null) return null;
            var scope = declared.AncestorsAndSelf().FirstOrDefault(n => n is CatchClauseSyntax or CommonForEachStatementSyntax or ForStatementSyntax or UsingStatementSyntax or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax ||
                                                                        n is BlockSyntax && n.Parent is not CatchClauseSyntax and not CommonForEachStatementSyntax);
            if (scope is null || scope.Parent == member || scope.Span.Contains(used.Span)) return null;
            var (what, start) = scope switch
            {
                CatchClauseSyntax => ("the catch clause", scope),
                CommonForEachStatementSyntax or ForStatementSyntax => ("the loop", scope),
                UsingStatementSyntax => ("the using block", scope),
                AnonymousFunctionExpressionSyntax => ("the lambda", scope),
                LocalFunctionStatementSyntax => ("the local function", scope),
                { Parent: TryStatementSyntax } => ("the try block", scope.Parent),
                { Parent: WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax } => ("the loop", scope.Parent),
                { Parent: IfStatementSyntax or ElseClauseSyntax } => ("the if block", scope.Parent),
                _ => ("the block", scope),
            };
            return $"{name} is declared in line {Line(declared)} and exists only in {what} that begins in line {Line(start!)}. To use its value here, declare a variable before that, and set it inside.";
        }

        /// <summary>A type that is in none of the projects and assemblies this code can see: it has to be made, not looked for.</summary>
        static string? Nowhere(SemanticModel model, SyntaxNode node, string root, CancellationToken token)
        {
            if (node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().FirstOrDefault() is not { } used || used.Parent is AttributeSyntax or UsingDirectiveSyntax or QualifiedNameSyntax) return null;
            var name = used.Identifier.ValueText;
            var own = model.Compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type, token).Select(t => t.Name).Distinct(StringComparer.Ordinal).ToList();
            var close = NameSimilarity.Closest(name, own, threshold: 0.75);
            var folder = PathUtil.Relative(root, Path.GetDirectoryName(model.SyntaxTree.FilePath) ?? root).Replace('\\', '/').Trim('/');
            var file = (folder.Length is 0 || folder == "." ? "" : folder + "/") + name + ".cs";
            return $"There is no type {name} in this project or in what it uses, so there is nothing to look for." + (close.Count > 0 ? $" Did you mean {string.Join(", ", close)}?" : "") +
                   $" If this change needs it, create it now: write {file}. Otherwise use a type that is there.";
        }

        static string Free(string name, SyntaxNode body)
        {
            var taken = body.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText).ToList();
            return !taken.Contains(name) ? name : name + "Error";
        }

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
