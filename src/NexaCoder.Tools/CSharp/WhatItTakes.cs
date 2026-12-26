using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What a call or an assignment wants instead of the value it was given. The compiler names two types that differ in one letter (DataGridViewAutoSizeColumnMode and
    /// DataGridViewAutoSizeColumnsMode), and an 8B model sent the same line until it was stopped. Of a method of the repository the compiler says only that it takes no two arguments.
    /// </summary>
    static class WhatItTakes
    {
        const int MaxShown = 3;
        const int MaxValues = 12;

        public static bool Explains(string error) => error is "CS1501" or "CS1503" or "CS7036" or "CS0029" or "CS0266";

        public static string? Hint(SemanticModel model, string error, SyntaxNode node, CancellationToken token)
        {
            if (error is "CS0029" or "CS0266")
            {
                var value = node.AncestorsAndSelf().OfType<ExpressionSyntax>().FirstOrDefault();
                var wants = value is null ? null : model.GetTypeInfo(value, token).ConvertedType;
                return value is null ? null : Value(model, value, new[] { wants }, null, token) ?? CastBack.Hint(model, value, wants, token);
            }

            var argument = error == "CS1503" ? node.FirstAncestorOrSelf<ArgumentSyntax>() : null;
            var call = (argument ?? node).AncestorsAndSelf().FirstOrDefault(n => n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax);
            if (call is null) return null;
            var made = call as BaseObjectCreationExpressionSyntax;
            var candidates = (made is not null ? (model.GetTypeInfo(made, token).Type as INamedTypeSymbol)?.InstanceConstructors.AsEnumerable() : model.GetMemberGroup(((InvocationExpressionSyntax)call).Expression, token).OfType<IMethodSymbol>())?.ToList();
            if (candidates is not { Count: > 0 }) return null;
            int index = argument?.Parent is ArgumentListSyntax list ? list.Arguments.IndexOf(argument) : -1;
            var wanted = index < 0 ? new List<ITypeSymbol>() : candidates.Where(c => c.Parameters.Length > index).Select(c => c.Parameters[index].Type).ToList();
            var name = made is not null ? "new " + candidates[0].ContainingType.Name : candidates[0].Name;
            if (argument is not null && Value(model, argument.Expression, wanted, name, token) is { } value2) return value2;

            var own = candidates.Where(c => c.OriginalDefinition.DeclaringSyntaxReferences.Length > 0).ToList();
            if (own.Count == 0) return null;
            var takes = string.Join("; ", own.Take(MaxShown).Select(c => $"{name}({string.Join(", ", c.Parameters.Select(p => p.Type.ToMinimalDisplayString(model, node.SpanStart) + " " + p.Name))}) in {Place(c, token)}"));
            var hint = $"There is {takes}{(own.Count > MaxShown ? "; ..." : "")}.";

            // An interface was made for the class, and here it is still the class.
            if (argument is not null && model.GetTypeInfo(argument.Expression, token).Type is { TypeKind: TypeKind.Interface } given && wanted.Count == 1 && wanted[0].AllInterfaces.Contains(given, SymbolEqualityComparer.Default))
            {
                hint += $" To give it an {given.Name}, make the type of that parameter {given.Name}.";
            }

            if (error == "CS7036" && candidates.Count == 1 && LeftOut(model, call, candidates[0], token) is { } missing) hint += " " + missing;
            return hint;
        }

        /// <summary>
        /// The argument that really is missing. The compiler counts from the left: of "new Order(customerName, (int)quantityBox.Value, unitPrice)" for (id, customer, quantity, unitPrice) it says
        /// that nothing corresponds to unitPrice, and an 8B model sent that same line seven times. The names tell that it is id.
        /// </summary>
        static string? LeftOut(SemanticModel model, SyntaxNode call, IMethodSymbol method, CancellationToken token)
        {
            const int MaxParameters = 8;
            var list = call switch { InvocationExpressionSyntax i => i.ArgumentList, BaseObjectCreationExpressionSyntax o => o.ArgumentList, _ => null };
            var parameters = method.Parameters;
            if (list is not { Arguments: { Count: > 0 } arguments } || arguments.Count >= parameters.Length || parameters.Length > MaxParameters || arguments.Any(a => a.NameColon is not null) || parameters.Any(p => p.IsOptional || p.IsParams)) return null;

            // Every way to give the arguments, in their order, to some of the parameters.
            (int Score, int[] To)? best = null;
            int first = 0;
            bool isTie = false;
            for (int set = 0; set < 1 << parameters.Length; set++)
            {
                var to = Enumerable.Range(0, parameters.Length).Where(p => (set & (1 << p)) != 0).ToArray();
                if (to.Length != arguments.Count || !to.Select((p, i) => Fits(arguments[i].Expression, parameters[p].Type)).All(f => f)) continue;
                int score = to.Select((p, i) => Alike(arguments[i].Expression, parameters[p].Name)).Sum();
                if (to[to.Length - 1] == arguments.Count - 1) first = score;
                isTie = best is { } b && b.Score == score || isTie && score <= best?.Score;
                if (best is null || score > best.Value.Score) best = (score, to);
            }

            if (best is not { } found || isTie || found.Score <= first) return null;
            var missing = parameters.Where((_, p) => !found.To.Contains(p)).Select(p => p.Name).ToList();
            var written = string.Join(", ", parameters.Select((p, i) => Array.IndexOf(found.To, i) is >= 0 and var at ? arguments[at].ToString() : p.Name));
            var name = call is InvocationExpressionSyntax invocation ? invocation.Expression.ToString() : "new " + method.ContainingType.Name;
            var own = call.Ancestors().OfType<ClassDeclarationSyntax>().FirstOrDefault()?.Members.OfType<ConstructorDeclarationSyntax>().SelectMany(c => c.ParameterList.Parameters).Select(p => p.Identifier.ValueText).Where(missing.Contains).Distinct().ToList();
            return $"By the names, what is missing is {string.Join(" and ", missing)}: {name}({written})." + (own is { Count: > 0 } ? $" {string.Join(" and ", own)} came with the constructor of this class: use {(own.Count == 1 ? "that" : "those")}." : "");

            bool Fits(ExpressionSyntax value, ITypeSymbol type) => model.GetTypeInfo(value, token).Type is not { TypeKind: not TypeKind.Error } || model.ClassifyConversion(value, type) is { Exists: true, IsExplicit: false };

            static int Alike(ExpressionSyntax value, string parameter)
            {
                var names = value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(n => n.Identifier.ValueText.TrimStart('_')).ToList();
                return names.Any(n => n.Equals(parameter, StringComparison.OrdinalIgnoreCase)) ? 3
                    : names.Any(n => n.IndexOf(parameter, StringComparison.OrdinalIgnoreCase) >= 0 || n.Length > 2 && parameter.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) ? 2 : 0;
            }
        }

        /// <summary>A value of another enum: the same name in the one that is wanted, or what that one has.</summary>
        static string? Value(SemanticModel model, ExpressionSyntax value, IEnumerable<ITypeSymbol?> wanted, string? called, CancellationToken token)
        {
            if (value is not MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: { } name } } } written || model.GetTypeInfo(value, token).Type is not { TypeKind: TypeKind.Enum } given) return null;
            var enums = wanted.Select(Plain).OfType<ITypeSymbol>().Where(t => t.TypeKind == TypeKind.Enum && !SymbolEqualityComparer.Default.Equals(t, given)).Distinct<ITypeSymbol>(SymbolEqualityComparer.Default).ToList();
            var type = enums.FirstOrDefault(t => Values(t).Contains(name)) ?? (enums.Count == 1 ? enums[0] : null);
            if (type is null) return null;
            var shown = written.Expression.ToString().Contains('.') ? type.ToDisplayString() : type.ToMinimalDisplayString(model, value.SpanStart);
            var why = $"{(called is null ? "here belongs" : called + " takes")} a {type.Name}, not a {given.Name}";
            if (Values(type).Contains(name)) return $"Write {shown}.{name}: {why}.";
            var values = Values(type).ToList();
            return $"{char.ToUpperInvariant(why[0])}{why.Substring(1)}. It has: {string.Join(", ", values.Take(MaxValues))}{(values.Count > MaxValues ? ", ..." : "")}.";
        }

        static ITypeSymbol? Plain(ITypeSymbol? type) => type is INamedTypeSymbol { OriginalDefinition: { SpecialType: SpecialType.System_Nullable_T } } nullable ? nullable.TypeArguments[0] : type;

        static IEnumerable<string> Values(ITypeSymbol type) => type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => f.Name);

        static string Place(IMethodSymbol method, CancellationToken token)
        {
            var at = method.OriginalDefinition.DeclaringSyntaxReferences[0].GetSyntax(token).GetLocation().GetLineSpan();
            return $"{Path.GetFileName(at.Path)} line {at.StartLinePosition.Line + 1}";
        }
    }
}
