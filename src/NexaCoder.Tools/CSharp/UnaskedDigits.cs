using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A decimal that is written for a program to read, with a number of digits nobody asked for. For "the prices in the CSV have a point whatever the language of
    /// Windows is" an 8B model wrote Price.ToString("F2", CultureInfo.InvariantCulture): 1000 becomes 1000.00, and 1.255 is not 1.255 any more.
    /// What is shown to people (the language of the PC, no InvariantCulture) is left alone, and so is a double or something that was calculated by a division.
    /// </summary>
    static class UnaskedDigits
    {
        /// <summary>Words about digits, or a number with some, in a request.</summary>
        static readonly Regex Asked = new(@"자리|반올림|(?:올림|내림)(?!차순)|버림|\bround|\bdigits?\b|\bdecimals?\b|\bprecision\b|\b[FN]\d\b|\d\.\d|#\.#", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex Fixed = new(@"^(?:[FfNn]\d{0,2}|[#0,]*[#0](?:\.[#0]+)?)$", RegexOptions.CultureInvariant);

        /// <summary>Whether the request says something about digits; then the format is taken for what was asked.</summary>
        public static bool IsAsked(string request) => Asked.IsMatch(request);

        /// <param name="before">The file before the change, empty for a new one.</param>
        /// <returns>What to tell the model, or null.</returns>
        public static string? Find(SemanticModel model, string request, string before, CancellationToken token)
        {
            if (IsAsked(request)) return null;
            var old = CSharpStructure.Parse(before).GetRoot(token);
            var holes = new HashSet<string>(old.DescendantNodes().OfType<InterpolationSyntax>().Where(i => i.FormatClause is null).Select(i => i.Expression.ToString()), StringComparer.Ordinal);
            foreach (var node in model.SyntaxTree.GetRoot(token).DescendantNodes())
            {
                var (value, format, instead) = node switch
                {
                    InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToString" } } } member, ArgumentList: { Arguments: { Count: 2 } given } }
                        when given[1].ToString().EndsWith("InvariantCulture", StringComparison.Ordinal) && given[0].Expression is LiteralExpressionSyntax text =>
                        (member.Expression, text.Token.ValueText, $"{member.Expression}.ToString({given[1]})"),
                    InterpolationSyntax { FormatClause: { } clause } hole when holes.Contains(hole.Expression.ToString()) || IsInvariant(hole) =>
                        (hole.Expression, clause.FormatStringToken.ValueText, "{" + hole.Expression + "}" + (holes.Contains(hole.Expression.ToString()) ? " as before" : "")),
                    _ => ((ExpressionSyntax?)null, "", ""),
                };
                if (value is null || !Fixed.IsMatch(format) || !IsExact(model, value, token)) continue;

                // Written like this already, here or elsewhere in the file: that is how this code does it.
                if (before.IndexOf("\"" + format + "\"", StringComparison.Ordinal) >= 0 || before.IndexOf(":" + format + "}", StringComparison.Ordinal) >= 0) continue;
                var changes = new[] { 1000m, 1.2345m }.Select(n => (From: n.ToString(CultureInfo.InvariantCulture), To: n.ToString(format, CultureInfo.InvariantCulture))).Where(c => c.From != c.To).ToList();
                if (changes.Count == 0) continue;
                return $"line {node.GetLocation().GetLineSpan().StartLinePosition.Line + 1} writes {value} with \"{format}\", so {string.Join(" and ", changes.Select(c => $"{c.From} becomes {c.To}"))}. " +
                       $"The request does not ask for a number of digits. Write {instead}, which keeps the value as it is.";
            }

            return null;
        }

        /// <summary>FormattableString.Invariant($"{price:F2}").</summary>
        static bool IsInvariant(InterpolationSyntax hole) =>
            hole.Parent is InterpolatedStringExpressionSyntax { Parent: ArgumentSyntax { Parent: { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Invariant" } } } } } } };

        /// <summary>A decimal that is there as it was given: a name, not a calculation, and nothing that a division has made.</summary>
        static bool IsExact(SemanticModel model, ExpressionSyntax value, CancellationToken token)
        {
            if (value is not (IdentifierNameSyntax or MemberAccessExpressionSyntax) || value.DescendantNodes().Any(n => n is InvocationExpressionSyntax)) return false;
            var type = model.GetTypeInfo(value, token).Type;
            if (type is INamedTypeSymbol { OriginalDefinition: { SpecialType: SpecialType.System_Nullable_T } } nullable) type = nullable.TypeArguments[0];
            if (type?.SpecialType != SpecialType.System_Decimal || model.GetSymbolInfo(value, token).Symbol is not { } symbol) return false;
            return !symbol.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).Any(d => d.DescendantNodes().Any(n =>
                n.IsKind(SyntaxKind.DivideExpression) || n is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Average" or "Divide" or "Round" } } } }));
        }
    }
}
