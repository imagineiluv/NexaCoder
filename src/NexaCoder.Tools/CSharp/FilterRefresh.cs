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
    /// A filter of a WPF collection view that asks for a property of the view model, and nothing that calls Refresh(). The view looks at each item once. An 8B model wrote
    /// "The filter is applied automatically when SearchText changes" next to such a filter, and typing changed nothing in the list.
    /// </summary>
    static class FilterRefresh
    {
        static readonly Regex Refreshes = new(@"\.\s*(?:Refresh|DeferRefresh)\s*\(|IsLiveFiltering", RegexOptions.CultureInvariant);

        /// <summary>What to tell the model about filters that are new in a file, or null.</summary>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            var known = new HashSet<string>(CSharpStructure.Parse(before).GetRoot(token).DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(IsFilter).Select(a => a.ToString()));
            foreach (var set in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(IsFilter))
            {
                if (known.Contains(set.ToString()) || !IsOfView(model, set, token) || AsksFor(model, set, token) is not { } asked) continue;
                if (model.Compilation.SyntaxTrees.Any(t => Refreshes.IsMatch(t.GetText(token).ToString()))) return null;

                var property = asked.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) as PropertyDeclarationSyntax;
                bool isAuto = property?.AccessorList?.Accessors.All(a => a.Body is null && a.ExpressionBody is null) == true;
                return $"line {set.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: the filter asks for {asked.Name}, and nothing calls Refresh(). A view asks its filter once for each item, and not again when {asked.Name} changes, " +
                       $"so the list stays as it is. Keep the view in a field and call Refresh() on it when {asked.Name} is set" +
                       (isAuto ? $": {{ get; set; }} does nothing then, so give {asked.Name} a field and a setter that sets it, tells the change like the other properties here, and calls Refresh()." : ".");
            }

            return null;
        }

        static bool IsFilter(AssignmentExpressionSyntax set) => set.IsKind(SyntaxKind.SimpleAssignmentExpression) && set.Left switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == "Filter",
            IdentifierNameSyntax name => name.Identifier.ValueText == "Filter" && set.Parent is InitializerExpressionSyntax, // new ListCollectionView(Orders) { Filter = Matches }
            _ => false,
        } && !set.Right.IsKind(SyntaxKind.NullLiteralExpression);

        static bool IsOfView(SemanticModel model, AssignmentExpressionSyntax set, CancellationToken token) =>
            model.GetSymbolInfo(set.Left, token).Symbol?.ContainingType is { } type && (type.Name == "ICollectionView" || type.AllInterfaces.Any(i => i.Name == "ICollectionView"));

        /// <summary>The property or field of this class that a filter asks for and that can change.</summary>
        static ISymbol? AsksFor(SemanticModel model, AssignmentExpressionSyntax set, CancellationToken token)
        {
            var owner = set.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } type ? model.GetDeclaredSymbol(type, token) : null;
            var body = set.Right is AnonymousFunctionExpressionSyntax ? set.Right
                : model.GetSymbolInfo(set.Right, token) is var found && (found.Symbol ?? found.CandidateSymbols.FirstOrDefault()) is IMethodSymbol method ? method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) : null;
            if (owner is null || body is null || body.SyntaxTree != model.SyntaxTree) return null;
            var asked = body.DescendantNodes().OfType<IdentifierNameSyntax>().Select(n => model.GetSymbolInfo(n, token).Symbol)
                .Where(s => SymbolEqualityComparer.Default.Equals(s?.ContainingType, owner) && s is IPropertySymbol { SetMethod: not null } or IFieldSymbol { IsReadOnly: false, IsConst: false }).ToList();
            return asked.FirstOrDefault(s => s is IPropertySymbol) ?? Behind(model, asked.FirstOrDefault(), owner, token);
        }

        /// <summary>SearchText for _searchText, when its setter sets that field.</summary>
        static ISymbol? Behind(SemanticModel model, ISymbol? field, INamedTypeSymbol owner, CancellationToken token) =>
            field is null ? null : owner.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(p => p.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).OfType<PropertyDeclarationSyntax>()
                .Any(d => d.AccessorList?.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration) && a.DescendantTokens().Any(t => t.ValueText == field.Name)) == true)) ?? field;
    }
}
