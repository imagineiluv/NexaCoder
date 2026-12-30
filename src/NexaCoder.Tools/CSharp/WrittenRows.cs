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
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Code that writes a table as text (CSV): a row with fewer or more columns than the header, and a quote that has to be doubled and is not. An 8B model wrote the
    /// header "Customer,Product,Price,Quantity" as it was asked, and rows of product, price and quantity; build and tests passed, and shown the change once more it said OK.
    /// </summary>
    internal static class WrittenRows
    {
        static readonly char[] Separators = { ',', ';', '\t', '|' };

        static readonly Regex DoubledQuote = new(
            @"따옴표[^.\n]{0,20}(?:두\s*번|두\s*개|2\s*번|2\s*개|겹쳐)|\bquot(?:e|es|ation marks?)\b[^.\n]{0,40}\b(?:doubl(?:ed|ing)|twice)\b|\bdoubl(?:e|ing) (?:the |any |every |each )?quot",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // "값에 쉼표나 줄바꿈이 있으면 큰따옴표로 감쌉니다", "values with a comma are quoted"
        static readonly Regex Quoted = new(@"따옴표[^.\n]{0,20}(?:감싸|감쌉|묶|두르|넣)|\b(?:quoted|(?:in|with) (?:double )?quot(?:es|ation marks))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex LineBreak = new(@"줄\s?바꿈|개행|\bline ?breaks?\b|\bnew ?lines?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex Quotes = new(@"Quot|Escap|Csv", RegexOptions.CultureInvariant);

        /// <summary>What is wrong with the rows that the changed code writes, with the name each is counted by.</summary>
        public static List<(string Stat, string Text)> Wrong(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            var found = new List<(string Stat, string Text)>();
            foreach (var file in files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target) && !CodingAgent.IsTestFile(display(f.Target))))
            {
                try
                {
                    var before = file.Original is not null && File.Exists(file.Original) ? TextFile.Read(file.Original).Text : "";
                    var root = CSharpStructure.Parse(TextFile.Read(file.Target).Text.Replace("\r\n", "\n")).GetRoot();
                    if (Columns(root, before) is { } columns) found.Add((AgentStats.ReviewColumns, $"{display(file.Target)}: {columns}"));
                    if (DoubledQuote.IsMatch(request) && !DoublesQuotes(root))
                    {
                        found.Add((AgentStats.ReviewQuotes, $"{display(file.Target)}: the request says that a quote inside a value is written twice, and no code does that: value.Replace(\"\\\"\", \"\\\"\\\"\")."));
                    }

                    if (Quoted.IsMatch(request) && root.ToString() != before.Replace("\r\n", "\n"))
                    {
                        if (OneValue(root) is { } one) found.Add((AgentStats.ReviewQuotes, $"{display(file.Target)}: {one}"));
                        if (LineBreak.IsMatch(request) && PairOnly(root) is { } pair) found.Add((AgentStats.ReviewQuotes, $"{display(file.Target)}: {pair}"));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Only a help.
                }
            }

            return found;
        }

        /// <summary>
        /// Code that looks for a comma in one value of a row and writes the others as they are: an 8B model did so for the customer, and wrote the product next to it without a look.
        /// A method with the value as its parameter, or a loop over the values, is for all of them.
        /// </summary>
        static string? OneValue(SyntaxNode root)
        {
            if (root.DescendantNodes().OfType<ExpressionSyntax>().Select(Read).OfType<Row>().Where(r => r.IsHeader).ToList() is not { Count: 1 } headers) return null;
            var looks = Looks(root).Where(l => l.For.Any(t => t.Length == 1 && t[0] == headers[0].Separator)).ToList();
            var places = looks.Select(l => l.Call.FirstAncestorOrSelf<StatementSyntax>()).Distinct().ToList();
            if (looks.Count == 0 || places.Count != 1 || looks.Select(l => l.On.ToString()).Distinct().Count() != 1) return null;
            var (call, on, _) = looks[0];
            var name = on.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().FirstOrDefault()?.Identifier.ValueText;
            if (on is IdentifierNameSyntax && call.Ancestors().Any(a => a switch
            {
                MethodDeclarationSyntax m => m.ParameterList.Parameters.Any(p => p.Identifier.ValueText == name),
                LocalFunctionStatementSyntax f => f.ParameterList.Parameters.Any(p => p.Identifier.ValueText == name),
                SimpleLambdaExpressionSyntax l => l.Parameter.Identifier.ValueText == name,
                ParenthesizedLambdaExpressionSyntax l => l.ParameterList.Parameters.Any(p => p.Identifier.ValueText == name),
                ForEachStatementSyntax e => e.Identifier.ValueText == name,
                ForStatementSyntax => true, // values[i]
                _ => false,
            }) || on is ElementAccessExpressionSyntax) return null;
            return $"line {LineOf(call)} looks for a comma or a quote in {on} only. Any other text of the row can have them too: move this into a method, static string Quote(string value), and call it for every text in the row.";
        }

        /// <summary>"\r\n" is looked for in a value, and "\n" is not.</summary>
        static string? PairOnly(SyntaxNode root)
        {
            var looks = Looks(root).ToList();
            if (looks.FirstOrDefault(l => l.For.Contains("\r\n")) is not { Call: { } call } || looks.SelectMany(l => l.For).Any(t => t is "\n" or "\r")) return null;
            return $"line {LineOf(call)} finds a line break in a value only when it is \\r\\n. It can be \\n alone too: look for '\\n' and '\\r'.";
        }

        /// <summary>value.Contains(','), value.IndexOfAny(new[] { ',', '"' }): where, in what, and for which texts. A variable or field with a text counts as the text.</summary>
        static IEnumerable<(InvocationExpressionSyntax Call, ExpressionSyntax On, IReadOnlyList<string> For)> Looks(SyntaxNode root)
        {
            var named = root.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(v => v.Initializer is not null).GroupBy(v => v.Identifier.ValueText, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Initializer!.Value, StringComparer.Ordinal);
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Contains" or "IndexOf" or "IndexOfAny" } } } member || call.ArgumentList.Arguments.Count == 0) continue;
                var given = call.ArgumentList.Arguments[0].Expression;
                if (given is IdentifierNameSyntax { Identifier: { ValueText: var name } } && named.TryGetValue(name, out var value)) given = value;
                yield return (call, member.Expression, given.DescendantTokens().Where(t => t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.CharacterLiteralToken)).Select(t => t.ValueText).ToList());
            }
        }

        /// <param name="Text">As it is in the code, for the model.</param>
        sealed record Row(char Separator, int Count, string Text, SyntaxNode Node, bool IsHeader);

        static string? Columns(SyntaxNode root, string before)
        {
            var rows = root.DescendantNodes().OfType<ExpressionSyntax>().Select(Read).OfType<Row>().ToList();
            // With two headers it is not known which one a row belongs to.
            if (rows.Where(r => r.IsHeader).ToList() is not { Count: 1 } headers || headers[0] is not { Count: >= 3 } header) return null;
            var lines = rows.Where(r => !r.IsHeader && r.Separator == header.Separator).ToList();
            if (lines.Count == 0 || lines.Any(l => l.Count == header.Count) || WritesInParts(root, header.Separator, rows)) return null;
            if (lines.FirstOrDefault(l => !before.Contains(l.Node.ToString()) || !before.Contains(header.Node.ToString())) is not { } line) return null;
            return $"the header in line {LineOf(header.Node)} has {header.Count} columns ({header.Text}), and the row in line {LineOf(line.Node)} has {line.Count} ({line.Text}). " +
                   "Write each column of the header in the row, in the same order.";
        }

        /// <summary>A text with columns: "A,B,C", $"{a},{b},{c}", or string.Join(",", a, b, c).</summary>
        static Row? Read(ExpressionSyntax node)
        {
            switch (node)
            {
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                    var text = literal.Token.ValueText.TrimEnd('\r', '\n');
                    foreach (var separator in Separators)
                    {
                        var names = text.Split(separator);
                        if (names.Length >= 3 && names.All(IsName)) return new Row(separator, names.Length, text, node, IsHeader: true);
                    }

                    return null;

                case InterpolatedStringExpressionSyntax row when IsLine(row):
                    return Separators.Select(s => Parts(row, s)).FirstOrDefault(r => r is not null);

                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Join" } }, Expression: var type } } join when type.ToString() is "string" or "String" or "System.String":
                    var arguments = join.ArgumentList.Arguments.Select(a => a.Expression).ToList();
                    if (arguments.Count == 0 || arguments[0] is not LiteralExpressionSyntax { Token: { Value: string or char } } by || by.Token.ValueText.Length != 1 || !Separators.Contains(by.Token.ValueText[0])) return null;
                    var values = arguments.Count == 2 ? Elements(arguments[1]) : arguments.Skip(1).ToList();
                    if (values is not { Count: >= 2 }) return null;
                    var shown = string.Join(by.Token.ValueText, values.Select(v => v.ToString()));
                    return new Row(by.Token.ValueText[0], values.Count, shown, node, values.All(v => v is LiteralExpressionSyntax { Token: { Value: string name } } && IsName(name)));

                default:
                    return null;
            }
        }

        static List<ExpressionSyntax>? Elements(ExpressionSyntax array) => array switch
        {
            ImplicitArrayCreationExpressionSyntax a => a.Initializer.Expressions.ToList(),
            ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.ToList(),
            _ => null,
        };

        /// <summary>The columns of an interpolated text, each with a value in it. "{a}, {b}" is a text for people.</summary>
        static Row? Parts(InterpolatedStringExpressionSyntax row, char separator)
        {
            var columns = new List<bool> { false };
            foreach (var part in row.Contents)
            {
                if (part is InterpolationSyntax)
                {
                    columns[columns.Count - 1] = true;
                    continue;
                }

                var text = ((InterpolatedStringTextSyntax)part).TextToken.ValueText;
                if (part == row.Contents.Last()) text = text.TrimEnd('\r', '\n');
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == separator) columns.Add(false);
                    else if (text[i] != '"') return null;
                }
            }

            return columns.Count >= 2 && columns.All(c => c) ? new Row(separator, columns.Count, string.Concat(row.Contents.Select(c => c.ToString())).Replace("\\r", "").Replace("\\n", ""), row, false) : null;
        }

        /// <summary>It is a whole line: written with its end, returned for each item, or put in a list.</summary>
        static bool IsLine(InterpolatedStringExpressionSyntax row) =>
            row.Contents.LastOrDefault() is InterpolatedStringTextSyntax last && last.TextToken.ValueText.EndsWith("\n", StringComparison.Ordinal) ||
            row.Parent is YieldStatementSyntax or LambdaExpressionSyntax ||
            row.Parent is ArgumentSyntax { Parent: { Parent: InvocationExpressionSyntax call } } && NameOf(call) is "AppendLine" or "WriteLine" or "WriteLineAsync" or "Add";

        /// <summary>Append(a).Append(","): the columns of such a row cannot be counted here.</summary>
        static bool WritesInParts(SyntaxNode root, char separator, List<Row> rows) =>
            root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(c => c.Expression is IdentifierNameSyntax || NameOf(c) is "Append" or "Write" or "WriteAsync" or "AppendFormat" or "Insert")
                .SelectMany(c => c.ArgumentList.Arguments)
                .Where(a => !rows.Any(r => r.Node == a.Expression))
                .SelectMany(a => a.Expression.DescendantTokens())
                .Any(t => (t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.CharacterLiteralToken) || t.IsKind(SyntaxKind.InterpolatedStringTextToken)) && t.ValueText.TrimStart().StartsWith(separator.ToString(), StringComparison.Ordinal));

        static bool IsName(string text) => text.Length is > 0 and <= 40 && !char.IsWhiteSpace(text[0]) && text.Any(char.IsLetter) && text.All(c => char.IsLetterOrDigit(c) || c is '_' or ' ' or '-' or '(' or ')' or '/' or '%' or '#' or '.');

        /// <summary>A text with two quotes in a row, code that looks at each character, or other code that may do it.</summary>
        static bool DoublesQuotes(SyntaxNode root)
        {
            var own = new HashSet<string>(root.DescendantNodes().Select(n => n switch { MethodDeclarationSyntax m => m.Identifier.ValueText, LocalFunctionStatementSyntax f => f.Identifier.ValueText, _ => null }).OfType<string>());
            var texts = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.InterpolatedStringTextToken) || t.IsKind(SyntaxKind.CharacterLiteralToken)).ToList();
            return texts.Any(t => t.ValueText.Contains("\"\"")) ||
                   !texts.Any(t => t.ValueText.Contains("\"")) || // named by AskedCharacters
                   texts.Any(t => t.IsKind(SyntaxKind.CharacterLiteralToken) && t.ValueText == "\"" && t.Parent?.Parent is BinaryExpressionSyntax or CaseSwitchLabelSyntax or ConstantPatternSyntax) ||
                   root.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(NameOf).Any(n => Quotes.IsMatch(n) && !own.Contains(n));
        }

        static string NameOf(InvocationExpressionSyntax call) => call.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            SimpleNameSyntax name => name.Identifier.ValueText,
            _ => "",
        };

        static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
