using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The values at which code decides (total >= SilverFrom, with SilverFrom = 300000), for a request that asks for tests of them. An 8B model that had to test
    /// "the exact amount and the one just below" wrote one test, with 1000 as the amount, and corrected what it expected until it passed.
    /// </summary>
    internal static class CodeLimits
    {
        const int MaxLimits = 8;

        /// <param name="Name">The constant, or the number as it is written.</param>
        /// <param name="WithHigher">Exactly this value goes with the higher ones: "x >= 100" and "x &lt; 100".</param>
        public sealed record Limit(decimal Value, string Name, bool WithHigher, int Line, string Text)
        {
            /// <summary>Where the first value of the other side is.</summary>
            public string Beside => WithHigher ? "just below" : "just above";

            public string Shown => Value.ToString("0.############", CultureInfo.InvariantCulture);
        }

        static readonly Regex Asked = new(
            @"경계|한계|한도|임계|문턱|기준\s?(?:값|금액|수량|점수)|바로\s*(?:아래|위|전|다음)|\b(?:boundar(?:y|ies)|limits?|thresholds?|edge\s+(?:cases?|values?)|just\s+(?:below|under|above|over))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>"경계 금액을 확인하는 테스트를 추가해 주세요", "add tests for the limits".</summary>
        public static bool AreAsked(string request) => CodingAgent.AsksForTests(request) && Asked.IsMatch(request);

        /// <summary>Those in a type, or in one member of it.</summary>
        public static IReadOnlyList<Limit> In(string text, string type, string? member = null)
        {
            var root = CSharpStructure.Parse(text.Replace("\r\n", "\n")).GetRoot();
            var constants = Constants(root);
            var found = new List<Limit>();
            foreach (var part in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.Identifier.ValueText == type).SelectMany(t => t.Members).Where(m => member is null || NameOf(m) == member))
            {
                foreach (var node in part.DescendantNodes())
                {
                    var (at, sign, other, valueIsRight) = node switch
                    {
                        BinaryExpressionSyntax b when Value(b.Right, constants) is not null => (b.Right, b.OperatorToken.ValueText, b.Left, true),
                        BinaryExpressionSyntax b when Value(b.Left, constants) is not null => (b.Left, b.OperatorToken.ValueText, b.Right, false),
                        RelationalPatternSyntax p => (p.Expression, p.OperatorToken.ValueText, null, true),
                        _ => ((ExpressionSyntax?)null, "", (ExpressionSyntax?)null, true),
                    };
                    if (at is null || sign is not ("<" or "<=" or ">" or ">=") || Value(at, constants) is not { } value) continue;
                    if (other is not null && (Value(other, constants) is not null || IsNoLimit(other, value))) continue;
                    if (node.Parent is ForStatementSyntax loop && loop.Condition == node) continue;
                    bool higher = valueIsRight ? sign is ">=" or "<" : sign is "<=" or ">";
                    if (found.Any(l => l.Value == value && l.WithHigher == higher)) continue;
                    found.Add(new Limit(value, at.ToString(), higher, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, node.ToString()));
                }
            }

            return found.Take(MaxLimits).ToList();
        }

        /// <summary>For the model before it starts.</summary>
        public static string Describe(string type, string display, IReadOnlyList<Limit> limits) =>
            $"Where the code of {type} ({display}) decides, read from it by NexaCoder:\n" +
              string.Join("\n", limits.Select(l => $"- line {l.Line}, `{l.Text}`{(l.Name == l.Shown || l.Text.Contains(l.Shown) ? "" : $" with {l.Name} = {l.Shown}")}: test exactly {l.Shown}, and a value {l.Beside} it"));

        /// <summary>What to tell the model about limits that no test it changed uses, or null.</summary>
        public static Task<string?> MissingAsync(ToolContext context, SymbolIndex index, string request, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            var tests = AreAsked(request) ? files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target) && CodingAgent.IsTestFile(context.Display(f.Target))).ToList() : new List<ChangedFile>();
            return tests.Count == 0 ? Task.FromResult<string?>(null) : Task.Run(() => Missing(context, index, request, tests, cancellationToken), cancellationToken);
        }

        static string? Missing(ToolContext context, SymbolIndex index, string request, List<ChangedFile> tests, CancellationToken cancellationToken)
        {
            var sources = context.Walker.EnumerateFiles(context.Root).Where(SyntaxChecker.IsCSharp).Take(20_000).ToList();
            index.Refresh(sources, context.Limits.MaxFileBytes, cancellationToken);
            var used = tests.Select(t => CSharpStructure.Parse(TextFile.Read(t.Target).Text).GetRoot(cancellationToken)).ToList();
            var lines = new List<string>();
            foreach (var (type, file, limits) in Named(index, sources, request, context))
            {
                foreach (var limit in limits)
                {
                    bool exact = used.Any(r => Uses(r, limit)), beside = used.Any(r => UsesBeside(r, limit));
                    if (exact && beside) continue;
                    var what = !exact && !beside ? $"exactly {limit.Shown}, and {limit.Beside} it" : exact ? $"{limit.Beside} {limit.Shown}" : $"exactly {limit.Shown}";
                    lines.Add($"- {what}: `{limit.Text}` in {type}, line {limit.Line} of {context.Display(file)}");
                }
            }

            return lines.Count == 0 ? null
                : $"The request asks for tests at the limits, and {string.Join(", ", tests.Select(t => context.Display(t.Target)))} has no test with these values:\n{string.Join("\n", lines)}\n" +
                  "Add a test for each, with exactly that value as input, and run the tests. Leave out one that a test reaches in another way.";
        }

        /// <summary>The types a request names, with their limits; for "Type.Member" those of the member.</summary>
        internal static IEnumerable<(string Type, string File, IReadOnlyList<Limit> Limits)> Named(SymbolIndex index, IReadOnlyList<string> sources, string request, ToolContext context)
        {
            foreach (var (name, _) in RequestLocator.Extract(request).Names)
            {
                var hits = index.Search(sources, name, null, 20).Where(h => h.Score == 100 && !CodingAgent.IsTestFile(context.Display(h.File))).ToList();
                if (hits.FirstOrDefault(h => h.Entry.IsType) is { } type)
                {
                    if (ReadLimits(type.File, type.Entry.Name, null) is { Count: > 0 } all) yield return (type.Entry.Name, type.File, all);
                }
                else if (hits.Count > 0 && hits.Select(h => h.Entry.Container).Distinct().Count() == 1)
                {
                    var container = hits[0].Entry.Container;
                    container = container.Substring(container.LastIndexOf('.') + 1);
                    if (ReadLimits(hits[0].File, container, hits[0].Entry.Name) is { Count: > 0 } some) yield return ($"{container}.{hits[0].Entry.Name}", hits[0].File, some);
                }
            }
        }

        static IReadOnlyList<Limit> ReadLimits(string file, string type, string? member)
        {
            try
            {
                return In(TextFile.Read(file).Text, type, member);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Array.Empty<Limit>(); // a help only
            }
        }

        static bool Uses(SyntaxNode test, Limit limit) =>
            Numbers(test).Any(n => n == limit.Value) || Names(test, limit).Any();

        /// <summary>A number next to the limit, on its other side: one less, or less than a hundredth of it. Or the constant with something taken away or added.</summary>
        static bool UsesBeside(SyntaxNode test, Limit limit)
        {
            var near = Math.Max(1m, Math.Abs(limit.Value) / 100);
            return Numbers(test).Any(n => limit.WithHigher ? n < limit.Value && limit.Value - n <= near : n > limit.Value && n - limit.Value <= near) ||
                   Names(test, limit).Any(n => (n.Parent is MemberAccessExpressionSyntax member ? member : n).Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.SubtractExpression or (int)SyntaxKind.AddExpression });
        }

        static IEnumerable<decimal> Numbers(SyntaxNode test) =>
            test.DescendantNodes().OfType<LiteralExpressionSyntax>().Where(l => l.IsKind(SyntaxKind.NumericLiteralExpression)).Select(Number).OfType<decimal>();

        static IEnumerable<SyntaxNode> Names(SyntaxNode test, Limit limit) =>
            test.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.ValueText == limit.Name.Substring(limit.Name.LastIndexOf('.') + 1));

        static Dictionary<string, decimal> Constants(SyntaxNode root)
        {
            var values = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var unclear = new HashSet<string>(StringComparer.Ordinal);
            void Add(string name, ExpressionSyntax? value)
            {
                if (value is null || Value(value, null) is not { } number || values.TryGetValue(name, out var known) && known != number) unclear.Add(name);
                else values[name] = number;
            }

            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case FieldDeclarationSyntax field when field.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword) || m.IsKind(SyntaxKind.ReadOnlyKeyword)):
                        foreach (var variable in field.Declaration.Variables) Add(variable.Identifier.ValueText, variable.Initializer?.Value);
                        break;
                    case LocalDeclarationStatementSyntax { IsConst: true } local:
                        foreach (var variable in local.Declaration.Variables) Add(variable.Identifier.ValueText, variable.Initializer?.Value);
                        break;
                    case PropertyDeclarationSyntax { ExpressionBody: { } body } property:
                        Add(property.Identifier.ValueText, body.Expression);
                        break;
                    case ParameterSyntax parameter:
                        unclear.Add(parameter.Identifier.ValueText); // hides a constant of the same name
                        break;
                }
            }

            foreach (var name in unclear) values.Remove(name);
            return values;
        }

        static decimal? Value(ExpressionSyntax? expression, Dictionary<string, decimal>? constants)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax inner: return Value(inner.Expression, constants);
                case CastExpressionSyntax cast: return Value(cast.Expression, constants);
                case PrefixUnaryExpressionSyntax minus when minus.IsKind(SyntaxKind.UnaryMinusExpression): return -Value(minus.Operand, constants);
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.NumericLiteralExpression): return Number(literal);
                case IdentifierNameSyntax name when constants is not null && constants.TryGetValue(name.Identifier.ValueText, out var value): return value;
                case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax or ThisExpressionSyntax } member when constants is not null && constants.TryGetValue(member.Name.Identifier.ValueText, out var value): return value;
                default: return null;
            }
        }

        static decimal? Number(LiteralExpressionSyntax literal)
        {
            try
            {
                return Convert.ToDecimal(literal.Token.Value, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                return null; // 1e300
            }
        }

        /// <summary>"list.Count > 0" and "text.IndexOf(x) >= 0" ask whether there is something; nobody means these with a limit.</summary>
        static bool IsNoLimit(ExpressionSyntax other, decimal value)
        {
            var name = other is InvocationExpressionSyntax call ? call.Expression : other;
            return (name as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText switch
            {
                "CompareTo" or "Compare" or "IndexOf" or "LastIndexOf" or "IndexOfAny" => true,
                "Count" or "Length" => value is 0 or 1,
                _ => false,
            };
        }

        static string? NameOf(MemberDeclarationSyntax member) => member switch
        {
            MethodDeclarationSyntax m => m.Identifier.ValueText,
            PropertyDeclarationSyntax p => p.Identifier.ValueText,
            _ => null,
        };
    }
}
