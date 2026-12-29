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
    /// A request says that the time of day does not count, and a new method gives a date back with the time that came in. An 8B model wrote a correct search for the next business day,
    /// "return current;" at its end, and said OK when it was asked to compare the change with the request.
    /// </summary>
    internal static class TimeOfDay
    {
        static readonly Regex Asked = new(
            @"(?:시각|시간)[^.\n]{0,20}(?:무시|상관\s?없|관계\s?없|버리|버려|빼고|떼고|0시)|\bignor\w*[^.\n]{0,25}\btime\b|\btime(?:s|\s+of\s+(?:the\s+)?day|\s+part)?\b[^.\n]{0,25}\b(?:ignored|not count|midnight)\b|\bdate only\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>What to say about the methods that keep the time; null when there are none, or the request does not speak of it.</summary>
        public static string? Kept(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            if (!Asked.IsMatch(request)) return null;
            foreach (var file in files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target) && !CodingAgent.IsTestFile(display(f.Target))))
            {
                try
                {
                    var before = file.Original is not null && File.Exists(file.Original) ? TextFile.Read(file.Original).Text.Replace("\r\n", "\n") : "";
                    foreach (var method in CSharpStructure.Parse(TextFile.Read(file.Target).Text.Replace("\r\n", "\n")).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
                    {
                        if (!IsDate(method.ReturnType) || before.Contains(method.ToString()) || Returned(method) is not { } found) continue;
                        return $"{display(file.Target)}, line {found.At.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: the request says that the time of day does not count, and {method.Identifier.ValueText} gives {found.At} back " +
                               $"with the time that {found.Parameter} came with. Take it off at the beginning: {found.Parameter} = {found.Parameter}.Date;";
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Only a help.
                }
            }

            return null;
        }

        /// <summary>The first expression that is returned with the time of a parameter still in it.</summary>
        static (ExpressionSyntax At, string Parameter)? Returned(MethodDeclarationSyntax method)
        {
            // Name of a parameter or variable, and the parameter its time is from.
            var from = method.ParameterList.Parameters.Where(p => p.Type is { } type && IsDate(type)).ToDictionary(p => p.Identifier.ValueText, p => p.Identifier.ValueText, StringComparer.Ordinal);
            if (from.Count == 0) return null;
            var nodes = method.DescendantNodes().ToList();
            // "start = start.Date;" anywhere: it is thought of.
            foreach (var set in nodes.OfType<AssignmentExpressionSyntax>().Where(a => a.Left is IdentifierNameSyntax name && from.ContainsKey(name.Identifier.ValueText) && Sources(a.Right).All(s => s is null)))
            {
                from.Remove(((IdentifierNameSyntax)set.Left).Identifier.ValueText);
            }

            foreach (var node in nodes)
            {
                var (name, value) = node switch
                {
                    VariableDeclaratorSyntax { Initializer: { } first } v => (v.Identifier.ValueText, first.Value),
                    AssignmentExpressionSyntax { Left: IdentifierNameSyntax left } a when !from.ContainsKey(left.Identifier.ValueText) => (left.Identifier.ValueText, a.Right),
                    _ => ("", null),
                };
                if (value is not null && Sources(value).FirstOrDefault(s => s is not null && from.ContainsKey(s)) is { } source) from[name] = from[source];
            }

            var given = nodes.OfType<ReturnStatementSyntax>().Select(r => r.Expression).Append(method.ExpressionBody?.Expression);
            foreach (var expression in given)
            {
                if (expression is not null && Sources(expression).FirstOrDefault(s => s is not null && from.ContainsKey(s)) is { } source) return (expression, from[source]);
            }

            return null;
        }

        /// <summary>The variables that the time of a date comes from: "start" of start.AddDays(1), null for start.Date and for what is not known.</summary>
        static IEnumerable<string?> Sources(ExpressionSyntax value)
        {
            switch (value)
            {
                case IdentifierNameSyntax name:
                    return new[] { name.Identifier.ValueText };
                case ParenthesizedExpressionSyntax inside:
                    return Sources(inside.Expression);
                case ConditionalExpressionSyntax either:
                    return Sources(either.WhenTrue).Concat(Sources(either.WhenFalse));
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "AddDays" or "AddMonths" or "AddYears" } } } add }:
                    return Sources(add.Expression);
                default:
                    return new string?[] { null };
            }
        }

        static bool IsDate(TypeSyntax type) => type.ToString().TrimEnd('?') is "DateTime" or "System.DateTime";
    }
}
