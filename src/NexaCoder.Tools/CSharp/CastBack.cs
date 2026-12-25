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
    /// A class takes an interface now, and keeps it in a field of the old class: "_inventory = inventory as Inventory". The compiler asks for that ("are you missing a
    /// cast?"), an 8B model did it, and the tests with the real class passed. With any other IInventory the field is null.
    /// </summary>
    static class CastBack
    {
        /// <summary>For CS0266 and CS1503: what to change instead of the cast that the compiler asks for, or null.</summary>
        public static string? Hint(SemanticModel model, ExpressionSyntax value, ITypeSymbol? wanted, CancellationToken token) =>
            IsBack(model.GetTypeInfo(value, token).Type, wanted) && Place(model, value, token) is { } place
                ? $"Do not cast it: that is only right for {wanted!.Name}, and not for any other {model.GetTypeInfo(value, token).Type!.Name}. {place}" : null;

        /// <summary>What to tell the model about casts that are new in a file, or null.</summary>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            var known = new HashSet<string>(CSharpStructure.Parse(before).GetRoot(token).DescendantNodes().Select(Cast).OfType<(ExpressionSyntax, ExpressionSyntax, bool)>().Select(c => c.Item1.ToString()));
            foreach (var node in model.SyntaxTree.GetRoot(token).DescendantNodes())
            {
                if (Cast(node) is not { } cast || known.Contains(cast.Whole.ToString()) || model.GetSymbolInfo(cast.Value, token).Symbol is not IParameterSymbol) continue;
                var type = model.GetTypeInfo(cast.Value, token).Type;
                var wanted = model.GetTypeInfo(cast.Whole, token).Type;
                if (!IsBack(type, wanted) || Place(model, cast.Whole, token) is not { } place) continue;
                return $"line {Line(node)}: {cast.Whole} {(cast.IsAs ? "is null" : "throws")} for every {type!.Name} that is no {wanted!.Name}, such as a fake in a test. {place}";
            }

            return null;
        }

        static (ExpressionSyntax Whole, ExpressionSyntax Value, bool IsAs)? Cast(SyntaxNode node) => node switch
        {
            BinaryExpressionSyntax tried when tried.IsKind(SyntaxKind.AsExpression) => (tried, tried.Left, true),
            CastExpressionSyntax cast => (cast, cast.Expression, false),
            _ => null,
        };

        /// <summary>From an interface of the repository to a class of it that has the interface.</summary>
        static bool IsBack(ITypeSymbol? from, ITypeSymbol? to) =>
            from is { TypeKind: TypeKind.Interface } && to is { TypeKind: TypeKind.Class } && from.Locations.Any(l => l.IsInSource) && to.Locations.Any(l => l.IsInSource) &&
            to.AllInterfaces.Contains((INamedTypeSymbol)from, SymbolEqualityComparer.Default);

        /// <summary>What the value is put into, with the type that it has to have.</summary>
        static string? Place(SemanticModel model, ExpressionSyntax value, CancellationToken token)
        {
            var from = value is BinaryExpressionSyntax { Left: var left } ? left : value is CastExpressionSyntax { Expression: var inner } ? inner : value;
            var type = model.GetTypeInfo(from, token).Type!.Name;
            ExpressionSyntax whole = value;
            while (whole.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression }) whole = (ExpressionSyntax)whole.Parent; // x as C ?? throw ...
            var target = whole.Parent switch
            {
                AssignmentExpressionSyntax set when set.Right == whole => model.GetSymbolInfo(set.Left, token).Symbol,
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: { Parent: FieldDeclarationSyntax } } declared } => model.GetDeclaredSymbol(declared, token),
                ArgumentSyntax { Parent: ArgumentListSyntax { Parent: ExpressionSyntax call } list } argument when model.GetSymbolInfo(call, token) is var info =>
                    Parameter((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) as IMethodSymbol, list.Arguments.IndexOf(argument)),
                _ => null,
            };
            if (target is not (IFieldSymbol or IPropertySymbol or IParameterSymbol) || target.Locations.FirstOrDefault(l => l.IsInSource) is not { } at) return null;
            var where = $"line {at.GetLineSpan().StartLinePosition.Line + 1}{(at.SourceTree == value.SyntaxTree ? "" : " of " + System.IO.Path.GetFileName(at.SourceTree!.FilePath))}";
            var kind = target is IFieldSymbol ? "field" : target is IPropertySymbol ? "property" : "parameter";
            return $"Make the {kind} {target.Name} in {where} {(IsVowel(type) ? "an" : "a")} {type} too, and give it the value without a cast.";
        }

        static IParameterSymbol? Parameter(IMethodSymbol? method, int index) => method is null || index < 0 || index >= method.Parameters.Length ? null : method.Parameters[index];

        static bool IsVowel(string name) => "AEIOU".IndexOf(name[0]) >= 0;

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
