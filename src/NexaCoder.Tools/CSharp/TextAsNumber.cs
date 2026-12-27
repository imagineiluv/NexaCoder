using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A text that is made a number and a text again: Convert.ToInt32(cell.Value) and then Remove(id.ToString()). An 8B model takes every id for a number;
    /// when Remove wanted a string it added ToString(). That compiles, and throws at run time for an id like "A-002".
    /// </summary>
    static class TextAsNumber
    {
        static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "int", "Int32", "long", "Int64" };

        /// <summary>What to tell the model, or null. What the code had before is not named.</summary>
        public static string? Found(string? before, string updated)
        {
            var now = All(updated);
            if (now.Count == 0) return null;
            var known = new HashSet<string>(before is null ? Array.Empty<string>() : All(before).Select(f => f.Code), StringComparer.Ordinal);
            var found = now.FirstOrDefault(f => !known.Contains(f.Code));
            return found.Code is null ? null
                : $"line {found.Line}: {found.Code} makes a number of a text, and it is only used as a text again{(found.Used == found.Line ? "" : $" (line {found.Used})")}. " +
                  "A text that is no number, such as the id \"A-002\", throws a FormatException there when the program runs. If it does not have to be a number, keep the text: " + found.Instead;
        }

        static List<(string Code, int Line, int Used, string Instead)> All(string text)
        {
            var found = new List<(string, int, int, string)>();
            if (text.IndexOf(".ToString()", StringComparison.Ordinal) < 0 || (text.IndexOf("Parse(", StringComparison.Ordinal) < 0 && text.IndexOf("Convert.ToInt", StringComparison.Ordinal) < 0)) return found;
            foreach (var call in CSharpStructure.Parse(text).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsConversion))
            {
                var source = OneLine(call.ArgumentList.Arguments[0].Expression);
                if (IsToString(call))
                {
                    found.Add((OneLine(call), Line(call), Line(call), $"{source} instead of {OneLine(call)}.ToString()."));
                    continue;
                }

                if (call.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: { Parent: LocalDeclarationStatementSyntax } } declared }) continue;
                var name = declared.Identifier.ValueText;
                var scope = declared.Ancestors().OfType<BlockSyntax>().FirstOrDefault();
                var uses = scope?.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.ValueText == name && i.SpanStart > declared.Span.End && !(i.Parent is MemberAccessExpressionSyntax of && of.Name == i)).ToList();
                if (uses is not { Count: > 0 } || !uses.All(IsToString)) continue;
                var type = call.ArgumentList.Arguments[0].Expression is ExpressionSyntax value && value.ToString().EndsWith(".Value", StringComparison.Ordinal) ? $"Convert.ToString({source})" : source;
                found.Add((OneLine(call), Line(call), Line(uses[0]), $"var {name} = {type}; and {name} instead of {name}.ToString()."));
            }

            return found;
        }

        /// <summary>int.Parse(x), Convert.ToInt32(x).</summary>
        static bool IsConversion(InvocationExpressionSyntax call) =>
            call.ArgumentList.Arguments.Count is 1 or 2 && call.Expression is MemberAccessExpressionSyntax { Expression: var on, Name: { Identifier: { ValueText: var method } } } &&
            (method == "Parse" && Types.Contains(on.ToString()) || method is "ToInt32" or "ToInt64" && on.ToString() == "Convert");

        /// <summary>Whether x.ToString() without a format is made of it.</summary>
        static bool IsToString(ExpressionSyntax expression) =>
            expression.Parent is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToString" } }, Parent: InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: 0 } } } } access && access.Expression == expression;

        static string OneLine(SyntaxNode node) => string.Join(" ", node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
