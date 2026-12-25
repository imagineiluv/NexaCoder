using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Lines that still read or write numbers and dates in the language of the PC, in a type that a request made independent of it. An 8B model gave
    /// CultureInfo.InvariantCulture to the Parse calls of a file format, and left the line that writes the file: $"{price}" does not look like a conversion.
    /// </summary>
    static class CultureLeft
    {
        const string Invariant = "InvariantCulture";
        const int MaxShown = 4;

        /// <summary>Whether the text uses it more often than before; without that nothing is looked for.</summary>
        public static bool IsAdded(string original, string updated) => Count(updated) > Count(original);

        /// <summary>What to tell the model, or null.</summary>
        /// <param name="original">The file before the request, empty for a new one.</param>
        public static string? Find(SemanticModel model, string original, CancellationToken token)
        {
            var before = CSharpStructure.Parse(original).GetRoot(token).DescendantNodes().OfType<TypeDeclarationSyntax>().ToLookup(t => t.Identifier.ValueText, t => Count(t.ToString()));
            var lines = new List<string>();
            var types = new List<string>();
            foreach (var type in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (type.Parent is TypeDeclarationSyntax || Count(type.ToString()) <= before[type.Identifier.ValueText].DefaultIfEmpty(0).Max()) continue;
                var found = type.DescendantNodes().Select(n => Left(model, n, token) is { } advice ? $"  line {n.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {advice}" : null).OfType<string>().Distinct().ToList();
                if (found.Count == 0) continue;
                types.Add(type.Identifier.ValueText);
                lines.AddRange(found);
            }

            if (lines.Count == 0) return null;
            return $"{string.Join(", ", types)} uses CultureInfo.InvariantCulture now, but these lines still depend on the language of the PC. Change them too, unless their text is only shown to people:\n" +
                   string.Join("\n", lines.Take(MaxShown)) + (lines.Count > MaxShown ? $"\n  ... and {lines.Count - MaxShown} more" : "");
        }

        static string? Left(SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            switch (node)
            {
                case InterpolatedStringExpressionSyntax text when !IsInvariant(model, text, token) && !IsForPeople(text):
                    var hole = text.Contents.OfType<InterpolationSyntax>().FirstOrDefault(i => Depends(model.GetTypeInfo(i.Expression, token).Type, i.FormatClause?.FormatStringToken.ValueText));
                    return hole is null ? null : $"{hole} writes a {Name(model.GetTypeInfo(hole.Expression, token).Type)} in that language. Write FormattableString.Invariant($\"...\") around the text.";

                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } call when !IsForPeople(call) && model.GetSymbolInfo(call, token).Symbol is IMethodSymbol method:
                    if (method.Parameters.Any(p => p.Type.Name is "IFormatProvider" or "CultureInfo")) return null;
                    var name = member.Name.Identifier.ValueText;
                    if (name == "ToString" && Depends(model.GetTypeInfo(member.Expression, token).Type, Format(call)))
                        return $"{Short(call)} writes a {Name(model.GetTypeInfo(member.Expression, token).Type)} in that language. Pass CultureInfo.InvariantCulture as the last argument.";
                    if (name is "Parse" or "TryParse" or "ParseExact" && Depends(method.ContainingType, null) ||
                        name is "ToDecimal" or "ToDouble" or "ToSingle" or "ToDateTime" && method.ContainingType.Name == "Convert" && method.Parameters[0].Type.SpecialType == SpecialType.System_String)
                        return $"{Short(call)} reads in that language. Pass CultureInfo.InvariantCulture{(name == "TryParse" ? $", with {(method.ContainingType.Name == "DateTime" ? "DateTimeStyles.None" : "NumberStyles.Number")} before the out argument" : " as the last argument")}.";
                    return null;

                case BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression) && !IsForPeople(sum) && model.GetTypeInfo(sum, token).Type?.SpecialType == SpecialType.System_String:
                    var part = new[] { sum.Left, sum.Right }.FirstOrDefault(e => Depends(model.GetTypeInfo(e, token).Type, null));
                    return part is null ? null : $"{Short(part)} is a {Name(model.GetTypeInfo(part, token).Type)} that is written in that language. Write {(part is IdentifierNameSyntax or MemberAccessExpressionSyntax ? part.ToString() : $"({part})")}.ToString(CultureInfo.InvariantCulture).";

                default:
                    return null;
            }
        }

        /// <summary>A type whose text differs from language to language. A date does not when its format has neither separators of the language nor names.</summary>
        static bool Depends(ITypeSymbol? type, string? format)
        {
            if (type is INamedTypeSymbol { OriginalDefinition: { SpecialType: SpecialType.System_Nullable_T } } nullable) type = nullable.TypeArguments[0];
            if (type?.SpecialType is SpecialType.System_Decimal or SpecialType.System_Double or SpecialType.System_Single) return true;
            if (type?.SpecialType != SpecialType.System_DateTime && !(type?.Name == "DateTimeOffset" && type.ContainingNamespace?.Name == "System")) return false;
            return string.IsNullOrEmpty(format) || (format!.Length == 1 ? "oOrRsu".IndexOf(format[0]) < 0 : format.IndexOfAny(new[] { '/', ':' }) >= 0 || format.Contains("MMM") || format.Contains("ddd") || format.Contains("t"));
        }

        static string? Format(InvocationExpressionSyntax call) => call.ArgumentList.Arguments.Count == 0 ? null : (call.ArgumentList.Arguments[0].Expression as LiteralExpressionSyntax)?.Token.ValueText;

        /// <summary>FormattableString.Invariant($"..."), string.Create(culture, $"..."), or a FormattableString that somebody formats later.</summary>
        static bool IsInvariant(SemanticModel model, InterpolatedStringExpressionSyntax text, CancellationToken token) =>
            model.GetTypeInfo(text, token).ConvertedType is { } type && type.SpecialType != SpecialType.System_String && type.Name is "FormattableString" or "IFormattable" ||
            text.Parent is ArgumentSyntax { Parent: { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Invariant" or "Create" } } } } } };

        /// <summary>The message of an exception.</summary>
        static bool IsForPeople(SyntaxNode node) =>
            node.Ancestors().TakeWhile(a => a is not StatementSyntax).OfType<ObjectCreationExpressionSyntax>().Any(o => o.Type.ToString().EndsWith("Exception", StringComparison.Ordinal));

        static string Name(ITypeSymbol? type) => type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).TrimEnd('?') ?? "value";

        static string Short(SyntaxNode node)
        {
            var text = string.Join(" ", node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length > 80 ? text.Substring(0, 80) + "..." : text;
        }

        static int Count(string text)
        {
            int count = 0;
            for (int i = text.IndexOf(Invariant, StringComparison.Ordinal); i >= 0; i = text.IndexOf(Invariant, i + Invariant.Length, StringComparison.Ordinal)) count++;
            return count;
        }
    }
}
