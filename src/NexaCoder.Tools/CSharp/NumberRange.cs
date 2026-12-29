using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A Windows Forms control for numbers that gets a value outside of its range: NumericUpDown goes from 0 to 100 unless Maximum is set, and throws when Value is more.
    /// An 8B model wrote unitPriceBox.Value = unitPrice in the constructor of a new window. The build passed, and the window could not be opened for a price of 3,000.
    /// </summary>
    internal static class NumberRange
    {
        // The Maximum each has when nothing sets it. Minimum is 0 for all of them.
        static readonly Dictionary<string, decimal> Defaults = new(StringComparer.Ordinal) { ["NumericUpDown"] = 100, ["ProgressBar"] = 100, ["TrackBar"] = 10 };

        /// <summary>The values of the changed windows that do not fit, as lines for the model; null when there are none.</summary>
        public static string? Describe(IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            var found = new List<string>();
            foreach (var window in files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target)).GroupBy(f => Window(f.Target), PathUtil.Comparer))
            {
                try
                {
                    var parts = new[] { window.Key + ".cs", window.Key + ".Designer.cs" }.Where(File.Exists).Select(p => (Path: p, Text: TextFile.Read(p).Text)).ToList();
                    var before = window.ToDictionary(f => f.Target, f => f.Original is not null && File.Exists(f.Original) ? TextFile.Read(f.Original).Text : "", PathUtil.Comparer);
                    found.AddRange(Find(parts).Where(p => before.TryGetValue(p.Path, out var old) && !old.Contains(p.Code)).Select(p => $"{display(p.Path)}, line {p.Line}: {p.Problem}"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Only a help.
                }
            }

            return found.Count == 0 ? null : string.Join("\n", found.Take(3));
        }

        internal static string Window(string path)
        {
            var name = path.Substring(0, path.Length - 3);
            return name.EndsWith(".Designer", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 9) : name;
        }

        internal static List<(string Path, int Line, string Code, string Problem)> Find(IReadOnlyList<(string Path, string Text)> parts)
        {
            var roots = parts.Select(p => (p.Path, Root: CSharpStructure.Parse(p.Text).GetRoot())).ToList();
            var controls = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var declared in roots.SelectMany(r => r.Root.DescendantNodes().OfType<VariableDeclarationSyntax>()))
            {
                foreach (var variable in declared.Variables)
                {
                    var type = Last(declared.Type is IdentifierNameSyntax { Identifier: { ValueText: "var" } } && variable.Initializer?.Value is ObjectCreationExpressionSyntax made ? made.Type : declared.Type);
                    if (Defaults.ContainsKey(type)) controls[variable.Identifier.ValueText] = type;
                }
            }

            var found = new List<(string, int, string, string)>();
            if (controls.Count == 0) return found;
            var set = roots.SelectMany(r => r.Root.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => a.IsKind(SyntaxKind.SimpleAssignmentExpression))
                .Select(a => (r.Path, Node: a, To: Target(a)))).Where(a => a.To is { } to && controls.ContainsKey(to.Control)).ToList();
            foreach (var (path, node, to) in set.Where(a => a.To!.Value.Property == "Value"))
            {
                var name = to!.Value.Control;
                if (IsPrepared(node, name)) continue;
                var limits = set.Where(a => a.To!.Value.Control == name && a.To.Value.Property == "Maximum").ToList();
                decimal? value = Number(node.Right);
                var code = $"{name}.Value = {node.Right}";
                int line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                if (limits.Count == 0)
                {
                    decimal most = Defaults[controls[name]];
                    if (value <= most || value is null && IsLimited(node.Right)) continue;
                    found.Add((path, line, node.ToString(), $"nothing sets {name}.Maximum, so it is {most.ToString(CultureInfo.InvariantCulture)}, and {code} throws an ArgumentOutOfRangeException {(value is null ? $"when {node.Right} is more than that" : "")}".TrimEnd() +
                        $". Set {name}.Maximum before, to the largest value it can get."));
                }
                else if (value is { } number && limits.All(l => Number(l.Node.Right) is not null))
                {
                    decimal most = limits.Max(l => Number(l.Node.Right)!.Value);
                    if (number > most) found.Add((path, line, node.ToString(), $"{code} throws an ArgumentOutOfRangeException: {name}.Maximum is {most.ToString(CultureInfo.InvariantCulture)}."));
                    else if (number > Defaults[controls[name]] && limits.All(l => l.Path == path && l.Node.SpanStart > node.SpanStart && l.Node.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>() == node.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>()))
                    {
                        found.Add((path, line, node.ToString(), $"{code} throws an ArgumentOutOfRangeException: {name}.Maximum is still {Defaults[controls[name]].ToString(CultureInfo.InvariantCulture)} there. Set Maximum before Value."));
                    }
                }
            }

            return found;
        }

        /// <summary>"this.box.Value = ..." or "new NumericUpDown { Value = ... }" of a variable.</summary>
        static (string Control, string Property)? Target(AssignmentExpressionSyntax set)
        {
            if (set.Left is MemberAccessExpressionSyntax member) return Control(member.Expression) is { } name ? (name, member.Name.Identifier.ValueText) : null;
            if (set.Left is not IdentifierNameSyntax property || set.Parent is not InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax made }) return null;
            return made.Parent switch
            {
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } => (variable.Identifier.ValueText, property.Identifier.ValueText),
                AssignmentExpressionSyntax given when Control(given.Left) is { } name => (name, property.Identifier.ValueText),
                _ => null,
            };
        }

        static string? Control(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax i => i.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.ValueText,
            _ => null,
        };

        static string Last(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            NullableTypeSyntax n => Last(n.ElementType),
            _ => "",
        };

        /// <summary>A number written in the code, also as the designer writes it: new decimal(new int[] { 999, 0, 0, 0 }).</summary>
        static decimal? Number(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case LiteralExpressionSyntax { Token: { Value: { } value } } when value is int or long or decimal or double or float or uint or ulong:
                    try
                    {
                        return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    }
                    catch (OverflowException)
                    {
                        return null;
                    }

                case PrefixUnaryExpressionSyntax minus when minus.IsKind(SyntaxKind.UnaryMinusExpression):
                    return -Number(minus.Operand);
                case ParenthesizedExpressionSyntax inside:
                    return Number(inside.Expression);
                case CastExpressionSyntax cast:
                    return Number(cast.Expression);
                case ObjectCreationExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } arguments } } made when Last(made.Type) is "decimal" or "Decimal" || made.Type is PredefinedTypeSyntax:
                    if (arguments[0].Expression is ArrayCreationExpressionSyntax { Initializer: { Expressions: { Count: 4 } bits } } && bits.Skip(1).All(b => Number(b) == 0)) return Number(bits[0]);
                    return arguments[0].Expression is ArrayCreationExpressionSyntax ? null : Number(arguments[0].Expression);
                default:
                    return null;
            }
        }

        /// <summary>Between BeginInit and EndInit, as the designer writes it, any value is taken.</summary>
        static bool IsPrepared(SyntaxNode node, string control) => node.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>()?.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Any(i => i.Expression is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "BeginInit" } } } begin && begin.Expression.DescendantTokens().Any(t => t.ValueText == control)) == true;

        /// <summary>The value comes from such a control itself, or is cut to a limit.</summary>
        static bool IsLimited(ExpressionSyntax value) => value.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any(m => m.Name.Identifier.ValueText is "Min" or "Clamp" or "Maximum" or "Minimum" or "Value");
    }
}
