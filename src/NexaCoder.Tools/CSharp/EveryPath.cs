using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Where a method ends without a value. "Not all code paths return a value" names the method, not the path: an 8B model whose loop returned or threw
    /// every time wrote about that sentence until it was stopped for repeating itself, three times, and ended with a build that fails. One line after the loop was missing.
    /// </summary>
    static class EveryPath
    {
        public static bool Explains(string id) => id is "CS0161" or "CS1643";

        public static string? Hint(SemanticModel model, SyntaxNode node)
        {
            foreach (var n in node.AncestorsAndSelf())
            {
                var (body, name) = n switch
                {
                    MethodDeclarationSyntax m => (m.Body, m.Identifier.ValueText),
                    LocalFunctionStatementSyntax f => (f.Body, f.Identifier.ValueText),
                    AccessorDeclarationSyntax a => (a.Body, "the " + a.Keyword.ValueText + " accessor"),
                    BaseMethodDeclarationSyntax o => (o.Body, "the operator"),
                    AnonymousFunctionExpressionSyntax l => (l.Block, "the lambda"),
                    _ => (null, ""),
                };
                if (body is not null) return $"{char.ToUpperInvariant(name[0])}{name.Substring(1)} can end without a value: {Open(model, body)}";
            }

            return null;
        }

        /// <summary>The place where a block can be left at its end.</summary>
        static string Open(SemanticModel model, BlockSyntax block)
        {
            switch (block.Statements.LastOrDefault(s => s is not LocalFunctionStatementSyntax))
            {
                case null:
                    return $"nothing is returned in the block of line {First(block)}.";
                case { } loop when loop is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax:
                    var sort = loop is ForStatementSyntax ? "for" : loop is CommonForEachStatementSyntax ? "foreach" : "while";
                    return $"after the {sort} loop of lines {First(loop)} to {Last(loop)} nothing is returned. Add one statement after line {Last(loop)}, behind the loop: " +
                           (loop.DescendantNodes().Any(d => d is ThrowStatementSyntax) && loop.DescendantNodes().Any(d => d is ReturnStatementSyntax)
                               ? "when the loop always returns or throws before it ends, that line is never reached, but the compiler needs it: throw new InvalidOperationException(); Otherwise return the value for that case."
                               : "return the value for the case that the loop ends without having returned one, or throw an exception.");
                case IfStatementSyntax @if:
                    return OfIf(model, @if);
                case SwitchStatementSyntax @switch when !@switch.Sections.SelectMany(s => s.Labels).Any(l => l is DefaultSwitchLabelSyntax):
                    return $"when no case of the switch of line {First(@switch)} matches, nothing is returned. Add default: with a return or a throw, or a return after line {Last(@switch)}.";
                case SwitchStatementSyntax @switch:
                    return $"a case of the switch of line {First(@switch)} ends with break, and nothing is returned after line {Last(@switch)}. Return a value in that case, or add a return after the switch.";
                case TryStatementSyntax @try:
                    if (@try.Catches.FirstOrDefault(c => Ends(model, c.Block)) is { } clause) return $"the catch clause of line {First(clause)} neither returns nor throws. Return a value there, use throw;, or return after line {Last(@try)}.";
                    return Ends(model, @try.Block) ? Open(model, @try.Block) : After(@try);
                case UsingStatementSyntax { Statement: BlockSyntax inner }:
                    return Open(model, inner);
                case LockStatementSyntax { Statement: BlockSyntax inner }:
                    return Open(model, inner);
                case CheckedStatementSyntax { Block: { } inner }:
                    return Open(model, inner);
                case BlockSyntax inner:
                    return Open(model, inner);
                case { } last:
                    return After(last);
            }
        }

        static string OfIf(SemanticModel model, IfStatementSyntax @if)
        {
            if (@if.Else is null) return $"when the condition of line {First(@if)} is false, nothing is returned. Add a return, or a throw, after line {Last(@if)}.";
            if (Ends(model, @if.Statement)) return @if.Statement is BlockSyntax then ? Open(model, then) : After(@if.Statement);
            return @if.Else.Statement switch
            {
                IfStatementSyntax next => OfIf(model, next),
                BlockSyntax otherwise => Open(model, otherwise),
                var single => After(single),
            };
        }

        static string After(StatementSyntax last) => $"nothing is returned after line {Last(last)}. Add a return, or a throw, there.";

        /// <summary>Whether the code goes on after a statement.</summary>
        static bool Ends(SemanticModel model, StatementSyntax statement) => model.AnalyzeControlFlow(statement) is { Succeeded: true, EndPointIsReachable: true };

        static int First(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        static int Last(SyntaxNode node) => node.GetLocation().GetLineSpan().EndLinePosition.Line + 1;
    }
}
