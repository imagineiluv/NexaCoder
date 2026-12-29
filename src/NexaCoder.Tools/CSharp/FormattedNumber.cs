using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A number that is read back from the text on the screen. The grid was filled with order.Total.ToString("N0"), and an 8B model colored the large orders with
    /// Convert.ToInt32(row.Cells[3].Value) >= 40000: "45,000" is no whole number for ToInt32 and int.Parse, so the window could not be opened. ToDecimal takes the comma.
    /// </summary>
    internal static class FormattedNumber
    {
        static readonly Regex Grouped = new(@"^(?:[Nn]\d*|[#0]+,[#0.,]+)$", RegexOptions.CultureInvariant);
        static readonly Regex InBraces = new(@"^\{0:(?<format>[^{}]+)\}$", RegexOptions.CultureInvariant);
        static readonly HashSet<string> Whole = new(StringComparer.Ordinal) { "int", "Int32", "long", "Int64", "short", "Int16" };
        static readonly HashSet<string> Converts = new(StringComparer.Ordinal) { "ToInt32", "ToInt64", "ToInt16" };

        /// <summary>The conversions of the changed windows that cannot read their text, as lines for the model; null when there are none.</summary>
        public static string? Describe(IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            var found = new List<string>();
            foreach (var window in files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target)).GroupBy(f => NumberRange.Window(f.Target), PathUtil.Comparer))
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

        internal static List<(string Path, int Line, string Code, string Problem)> Find(IReadOnlyList<(string Path, string Text)> parts)
        {
            var found = new List<(string, int, string, string)>();
            if (!parts.Any(p => p.Text.Contains("ToInt") || p.Text.Contains("Parse("))) return found;
            var roots = parts.Select(p => (p.Path, Root: CSharpStructure.Parse(p.Text).GetRoot())).ToList();
            var columns = Columns(roots.Select(r => r.Root));
            var texts = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
            foreach (var root in roots.Select(r => r.Root))
            {
                foreach (var node in root.DescendantNodes())
                {
                    if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Add" } }, Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Rows" } } } } } add)
                    {
                        for (int i = 0; i < add.ArgumentList.Arguments.Count; i++) Keep("cell " + i, add.ArgumentList.Arguments[i].Expression);
                    }
                    else if (node is AssignmentExpressionSyntax set && set.IsKind(SyntaxKind.SimpleAssignmentExpression) && Place(set.Left, columns) is { } to)
                    {
                        Keep(to, set.Right);
                    }
                }
            }

            foreach (var (path, root) in roots)
            {
                foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (Reads(call) is not { } better || Place(Source(call.ArgumentList.Arguments[0].Expression), columns) is not { } from || !texts.TryGetValue(from, out var made)) continue;
                    var code = OneLine(call);
                    var method = OneLine(call.Expression);
                    bool isTry = method.EndsWith(".TryParse", StringComparison.Ordinal);
                    found.Add((path, call.GetLocation().GetLineSpan().StartLinePosition.Line + 1, code,
                        $"{code} {(isTry ? "is false" : "throws a FormatException")} from 1,000 on: {(from.StartsWith("cell ", StringComparison.Ordinal) ? "the cell" : from)} holds the text of {OneLine(made)}, such as \"45,000\", and {method} takes no comma. " +
                        $"Write {better}{call.ArgumentList.ToString()}, which does{(isTry ? ", with a decimal" : "")}."));
                }
            }

            return found;

            void Keep(string place, ExpressionSyntax value)
            {
                if (IsGrouped(value)) texts[place] = value;
            }
        }

        /// <summary>int.Parse, int.TryParse and Convert.ToInt32: what reads the same text with commas, or null for another call.</summary>
        static string? Reads(InvocationExpressionSyntax call)
        {
            if (call.Expression is not MemberAccessExpressionSyntax { Expression: var on, Name: { Identifier: { ValueText: var method } } } || on.ToString().Split('.').Last() is not { } type) return null;
            int count = call.ArgumentList.Arguments.Count;
            if (count == 1 && type == "Convert" && Converts.Contains(method)) return "Convert.ToDecimal";
            return !Whole.Contains(type) ? null : (method, count) switch { ("Parse", 1) => "decimal.Parse", ("TryParse", 2) => "decimal.TryParse", _ => null };
        }

        /// <summary>The value that a text comes from: row.Cells[3].Value of "row.Cells[3].Value?.ToString() ?? """, also when a variable holds it.</summary>
        static ExpressionSyntax Source(ExpressionSyntax value, int depth = 0)
        {
            if (depth > 6) return value;
            return value switch
            {
                ParenthesizedExpressionSyntax p => Source(p.Expression, depth + 1),
                CastExpressionSyntax c => Source(c.Expression, depth + 1),
                PostfixUnaryExpressionSyntax sure when sure.IsKind(SyntaxKind.SuppressNullableWarningExpression) => Source(sure.Operand, depth + 1),
                BinaryExpressionSyntax either when either.IsKind(SyntaxKind.CoalesceExpression) || either.IsKind(SyntaxKind.AsExpression) => Source(either.Left, depth + 1),
                InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: 0 } }, Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToString" or "Trim" } } } text } => Source(text.Expression, depth + 1),
                InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } only }, Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToString" } } } convert } when convert.Expression.ToString() == "Convert" => Source(only[0].Expression, depth + 1),
                ConditionalAccessExpressionSyntax { WhenNotNull: InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax { Name: { Identifier: { ValueText: "ToString" } } } } } some => Source(some.Expression, depth + 1),
                IdentifierNameSyntax name when name.Ancestors().OfType<BlockSyntax>().LastOrDefault()?.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                    .Where(d => d.Identifier.ValueText == name.Identifier.ValueText).ToList() is { Count: 1 } declared && declared[0].Initializer is { } initial => Source(initial.Value, depth + 1),
                _ => value,
            };
        }

        /// <summary>"cell 3" for row.Cells[3].Value and for row.Cells["amountColumn"].Value, "totalLabel.Text" for the text of a control; else null.</summary>
        static string? Place(ExpressionSyntax value, IReadOnlyList<string> columns)
        {
            if (value is not MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: var property } } } member) return null;
            if (property == "Text") return member.Expression is ThisExpressionSyntax ? null : Last(member.Expression) is { Length: > 0 } control ? control + ".Text" : null;
            if (property is not ("Value" or "FormattedValue") || member.Expression is not ElementAccessExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } at } } cell || Last(cell.Expression) != "Cells") return null;
            int index = at[0].Expression switch
            {
                LiteralExpressionSyntax { Token: { Value: int number } } => number,
                LiteralExpressionSyntax { Token: { Value: string name } } => IndexOf(name),
                InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } of }, Expression: IdentifierNameSyntax { Identifier: { ValueText: "nameof" } } } => IndexOf(Last(of[0].Expression)),
                MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Index" or "Name" } } } column => IndexOf(Last(column.Expression)),
                _ => -1,
            };
            return index < 0 ? null : "cell " + index;

            int IndexOf(string name) => columns.TakeWhile(c => c != name).Count() is var i && i < columns.Count ? i : -1;
        }

        /// <summary>The columns of the grid in their order, when the window has one grid: Columns.AddRange(new DataGridViewColumn[] { this.idColumn, ... }).</summary>
        static IReadOnlyList<string> Columns(IEnumerable<SyntaxNode> roots)
        {
            var added = roots.SelectMany(r => r.DescendantNodes().OfType<InvocationExpressionSyntax>()).Where(i => i.Expression is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "AddRange" } }, Expression: var list } && Last(list) == "Columns").ToList();
            var values = added.Count == 1 ? added[0].DescendantNodes().OfType<InitializerExpressionSyntax>().FirstOrDefault()?.Expressions : null;
            return values is null ? Array.Empty<string>() : values.Value.Select(Last).ToList();
        }

        /// <summary>x.ToString("N0"), $"{x:N0}" and string.Format("{0:#,##0}", x): only a number, and with commas.</summary>
        static bool IsGrouped(ExpressionSyntax value) => value switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToString" } } }, ArgumentList: { Arguments: { Count: 1 or 2 } format } } =>
                format[0].Expression is LiteralExpressionSyntax { Token: { Value: string text } } && Grouped.IsMatch(text),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Format" } } }, ArgumentList: { Arguments: { Count: 2 } all } } =>
                all[0].Expression is LiteralExpressionSyntax { Token: { Value: string text } } && InBraces.Match(text) is { Success: true } braces && Grouped.IsMatch(braces.Groups["format"].Value),
            InterpolatedStringExpressionSyntax { Contents: { Count: 1 } only } => only[0] is InterpolationSyntax { FormatClause: { } clause } && Grouped.IsMatch(clause.FormatStringToken.ValueText),
            _ => false,
        };

        static string Last(ExpressionSyntax value) => value switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax name => name.Identifier.ValueText,
            MemberBindingExpressionSyntax bound => bound.Name.Identifier.ValueText,
            _ => "",
        };

        static string OneLine(SyntaxNode node) => string.Join(" ", node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
