using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Keys that are told apart in one place and not in the other: lines grouped with GroupBy(l => l.Product), and a stock that is kept in a
    /// Dictionary(StringComparer.OrdinalIgnoreCase). "Pen" and "pen" are two groups, each small enough, and one product.
    /// </summary>
    static class KeyComparer
    {
        static readonly Regex Ignoring = new(@"StringComparer\.\w+IgnoreCase", RegexOptions.CultureInvariant);

        static readonly HashSet<string> ByKey = new(StringComparer.Ordinal) { "TryGetValue", "ContainsKey", "Contains", "Add", "Remove", "TryAdd", "TryRemove", "GetOrAdd", "AddOrUpdate" };

        static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "Dictionary", "HashSet", "SortedDictionary", "SortedSet", "ConcurrentDictionary", "SortedList" };

        /// <summary>What to tell the model, or null.</summary>
        /// <param name="before">The file before the request: methods that are as they were are not looked at.</param>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            var known = new HashSet<string>(CSharpStructure.Parse(before).GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Select(m => m.ToString()));
            foreach (var method in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => !known.Contains(m.ToString())))
            {
                foreach (var node in method.DescendantNodes().OfType<ExpressionSyntax>())
                {
                    if (Apart(model, node, method, token) is not { } apart) continue;
                    foreach (var other in method.DescendantNodes().OfType<ExpressionSyntax>())
                    {
                        if (Key(other) is not { } key || !apart.Keys.Contains(Last(key)) || Of(model, other, token) is not { } used) continue;
                        return $"line {Line(node)}: {apart.Shown} tells \"Pen\" from \"pen\", and {used.Where} (line {Line(other)}) does not: it uses {used.Comparer}. " +
                               $"So one key there can be two here. Use the same: {apart.Instead(used.Comparer)}.";
                    }
                }
            }

            return null;
        }

        /// <summary>The comparer that a call or an indexer with a key ends up with, when it takes "A" and "a" for the same: StringComparer.OrdinalIgnoreCase, and where that is.</summary>
        public static (string Comparer, string Where)? Of(SemanticModel model, ExpressionSyntax lookup, CancellationToken token)
        {
            if (lookup is not InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: > 0 } } } call || Key(lookup) is not { } key) return null;
            int at = call.ArgumentList.Arguments.IndexOf(a => a.Expression == key);
            foreach (var body in HalfWay.Bodies(model, call, token).OfType<MethodDeclarationSyntax>())
            {
                if (at < 0 || at >= body.ParameterList.Parameters.Count || body.Parent is not TypeDeclarationSyntax type) continue;
                var parameter = body.ParameterList.Parameters[at].Identifier.ValueText;
                foreach (var used in body.DescendantNodes().OfType<ExpressionSyntax>())
                {
                    if (Key(used)?.ToString() != parameter || Collection(used) is not { } collection) continue;
                    if (MadeWith(type, collection) is { } made && Ignoring.Match(made) is { Success: true } found) return (found.Value, $"{type.Identifier.ValueText}.{body.Identifier.ValueText}");
                }
            }

            return null;
        }

        /// <summary>Code that makes keys of texts and tells upper from lower case: what it is, the names its keys have, and the same with a comparer.</summary>
        static (string Shown, HashSet<string> Keys, Func<string, string> Instead)? Apart(SemanticModel model, ExpressionSyntax node, MethodDeclarationSyntax method, CancellationToken token)
        {
            // lines.GroupBy(l => l.Product), ToDictionary, ToLookup
            if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "GroupBy" or "ToDictionary" or "ToLookup" } } } called } call &&
                call.ArgumentList.Arguments.FirstOrDefault()?.Expression is SimpleLambdaExpressionSyntax { ExpressionBody: MemberAccessExpressionSyntax member } && IsText(model, member, token) &&
                !call.ArgumentList.Arguments.Any(a => a.ToString().Contains("Comparer")))
            {
                var name = called.Name.ToString();
                return ($"{name}({call.ArgumentList.Arguments[0]})", new HashSet<string> { member.Name.Identifier.ValueText, "Key" },
                        comparer => $"{name}({string.Join(", ", call.ArgumentList.Arguments.Select(a => a.ToString()).Concat(new[] { comparer }))})");
            }

            // var needed = new Dictionary<string, int>(); ... needed[line.Product]
            if (node is ObjectCreationExpressionSyntax { Type: GenericNameSyntax { Identifier: { ValueText: var made } } type } creation && Collections.Contains(made) && type.TypeArgumentList.Arguments[0].ToString() is "string" or "String" &&
                (creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0) && creation.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Identifier: { ValueText: var local } } })
            {
                var keys = new HashSet<string>(method.DescendantNodes().OfType<ExpressionSyntax>().Where(e => Collection(e) == local).Select(Key).OfType<ExpressionSyntax>().Select(Last)) { "Key" };
                return keys.Count == 1 ? null : ($"the {type} {local}", keys, comparer => $"new {type}({comparer})");
            }

            return null;
        }

        /// <summary>The first argument of a call or an indexer.</summary>
        static ExpressionSyntax? Key(ExpressionSyntax expression) => expression switch
        {
            ElementAccessExpressionSyntax element => element.ArgumentList.Arguments.FirstOrDefault()?.Expression,
            InvocationExpressionSyntax call => call.ArgumentList.Arguments.FirstOrDefault()?.Expression,
            _ => null,
        };

        /// <summary>_stock of _stock[key] and _stock.TryGetValue(key, ...).</summary>
        static string? Collection(ExpressionSyntax expression) => expression switch
        {
            ElementAccessExpressionSyntax element => Last(element.Expression),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: var name } }, Expression: var on } } when ByKey.Contains(name) => Last(on),
            _ => null,
        };

        /// <summary>What a field or a property of a type is set to when it is made.</summary>
        static string? MadeWith(TypeDeclarationSyntax type, string name) =>
            type.DescendantNodes().Select(n => n switch
            {
                VariableDeclaratorSyntax { Parent: { Parent: FieldDeclarationSyntax } } field when field.Identifier.ValueText == name => field.Initializer?.ToString(),
                PropertyDeclarationSyntax property when property.Identifier.ValueText == name => property.Initializer?.ToString(),
                AssignmentExpressionSyntax set when Last(set.Left) == name && set.Ancestors().Any(a => a is ConstructorDeclarationSyntax) => set.Right.ToString(),
                _ => null,
            }).FirstOrDefault(t => t is not null);

        static bool IsText(SemanticModel model, ExpressionSyntax expression, CancellationToken token) => model.GetTypeInfo(expression, token).Type?.SpecialType == SpecialType.System_String;

        static string Last(ExpressionSyntax expression) => expression is MemberAccessExpressionSyntax member ? member.Name.Identifier.ValueText : expression.ToString();

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
