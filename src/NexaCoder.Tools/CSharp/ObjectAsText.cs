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
    /// An object that is written as text and has no text of its own: $"{order.Customer},{price}" gives "Shop.Customer,12.5". It compiles, and an 8B model that was told
    /// that the column with the customer is missing wrote just that.
    /// </summary>
    static class ObjectAsText
    {
        const int MaxShown = 3;

        static readonly string[] Telling = { "Name", "Title", "Code", "Id", "Number", "Text" };

        /// <summary>What to tell the model, or null.</summary>
        /// <param name="before">The file before the change: what it had is not named.</param>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            var known = new HashSet<string>(CSharpStructure.Parse(before).GetRoot(token).DescendantNodes().SelectMany(Written).Select(Key));
            var lines = new List<string>();
            foreach (var value in model.SyntaxTree.GetRoot(token).DescendantNodes().SelectMany(Written))
            {
                // What is known comes first: then the compiler only looks at the new code of a long file.
                if (known.Contains(Key(value)) || model.GetTypeInfo(value, token).Type is not { } type || !HasNoText(type) || !IsTaken(model, value, token)) continue;
                var line = $"line {value.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {value} is written as \"{Shown(type)}\", the name of its type{(type is IArrayTypeSymbol || IsList(type) ? "" : $": {type.Name} has no ToString()")}. {Instead(value, type)}";
                if (!lines.Contains(line)) lines.Add(line);
            }

            return lines.Count == 0 ? null : string.Join("\n", lines.Take(MaxShown)) + (lines.Count > MaxShown ? $"\n... and {lines.Count - MaxShown} more" : "");
        }

        /// <summary>The expressions that a node makes a text of.</summary>
        static IEnumerable<ExpressionSyntax> Written(SyntaxNode node)
        {
            switch (node)
            {
                case InterpolationSyntax hole:
                    return new[] { hole.Expression };
                case BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression):
                    return new[] { sum.Left, sum.Right };
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToString" } } } member, ArgumentList: { Arguments: { Count: 0 } } }:
                    return new[] { member.Expression };
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Append" or "Write" or "WriteLine" or "Format" or "Concat" or "Join" or "AppendFormat" } } } } call:
                    return call.ArgumentList.Arguments.Select(a => a.Expression);
                default:
                    return Enumerable.Empty<ExpressionSyntax>();
            }
        }

        /// <summary>Whether the compiler takes the value as an object there, to call its ToString().</summary>
        static bool IsTaken(SemanticModel model, ExpressionSyntax value, CancellationToken token)
        {
            switch (value.Parent)
            {
                case InterpolationSyntax:
                    return true;
                case BinaryExpressionSyntax sum:
                    return model.GetSymbolInfo(sum, token).Symbol is IMethodSymbol { ContainingType: { SpecialType: SpecialType.System_String } };
                case MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call }:
                    return model.GetSymbolInfo(call, token).Symbol is IMethodSymbol { Name: "ToString", ContainingType: { SpecialType: SpecialType.System_Object or SpecialType.System_ValueType } };
                case ArgumentSyntax { Parent: { Parent: InvocationExpressionSyntax call } } argument:
                    if (model.GetSymbolInfo(call, token).Symbol is not IMethodSymbol method || !IsWriter(method.ContainingType)) return false;
                    int at = call.ArgumentList.Arguments.IndexOf(argument);
                    var parameter = method.Parameters.Length == 0 ? null : method.Parameters[Math.Min(at, method.Parameters.Length - 1)];
                    return parameter?.Type.SpecialType == SpecialType.System_Object ||
                           parameter is { IsParams: true, Type: IArrayTypeSymbol { ElementType: { SpecialType: SpecialType.System_Object } } } && model.GetTypeInfo(value, token).ConvertedType?.SpecialType == SpecialType.System_Object;
                default:
                    return false;
            }
        }

        static bool IsWriter(INamedTypeSymbol type) =>
            type.SpecialType == SpecialType.System_String || type.Name is "StringBuilder" or "Console" or "Debug" or "Trace" || type.Name is "TextWriter" or "StreamWriter" or "StringWriter";

        /// <summary>A class, a struct or an array whose ToString() is that of object. Not one that only its real type can tell.</summary>
        static bool HasNoText(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol) return true;
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsAbstract || type.IsAnonymousType || type.IsTupleType || type.IsRecord || type.SpecialType != SpecialType.None) return false;
            for (var t = type; t is not null; t = t.BaseType)
            {
                if (t.TypeKind == TypeKind.Error) return false;
                if (t.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType) return true;
                if (t.GetMembers("ToString").OfType<IMethodSymbol>().Any(m => m.Parameters.Length == 0 && m.IsOverride)) return false;
            }

            return false;
        }

        static bool IsList(ITypeSymbol type) => type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable);

        static string Instead(ExpressionSyntax value, ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol || IsList(type)) return $"Write its items: string.Join(\", \", {value}).";
            var texts = new List<string>();
            for (var t = type; t is not null; t = t.BaseType)
            {
                texts.AddRange(t.GetMembers().Where(m => m is { DeclaredAccessibility: Accessibility.Public, IsStatic: false } && m is IPropertySymbol { IsIndexer: false, Type: { SpecialType: SpecialType.System_String } } or IFieldSymbol { Type: { SpecialType: SpecialType.System_String } }).Select(m => m.Name));
            }

            var best = Telling.SelectMany(w => texts.Where(n => n.EndsWith(w, StringComparison.Ordinal))).Concat(texts).FirstOrDefault();
            return best is null ? "Write the values of it that are meant." : $"Write what is meant, such as {value}.{best}.";
        }

        static string Shown(ITypeSymbol type) => type switch
        {
            IArrayTypeSymbol array => Shown(array.ElementType) + "[]",
            INamedTypeSymbol { IsGenericType: true } generic => $"{generic.ContainingNamespace}.{generic.MetadataName}[...]",
            _ => type.ContainingNamespace is { IsGlobalNamespace: false } space ? $"{space}.{type.MetadataName}" : type.MetadataName,
        };

        static string Key(ExpressionSyntax value) => string.Concat(value.Parent!.ToString().Where(c => !char.IsWhiteSpace(c)));
    }
}
