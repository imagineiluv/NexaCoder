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
    /// "(Order)orderGrid.SelectedRows[0].DataBoundItem" where the rows of the grid are written with Rows.Add: without a DataSource there is no bound item, it is always null. An 8B
    /// model wrote a delete button like that; it compiles, and the first click on it fails.
    /// </summary>
    static class UnboundRow
    {
        const string Item = "DataBoundItem", Grid = "System.Windows.Forms.DataGridView";
        const int MaxCells = 6;

        public static bool MayHave(string text) => text.IndexOf(Item, StringComparison.Ordinal) >= 0;

        /// <param name="before">The file before the change, empty for a new one.</param>
        /// <returns>What to tell the model, or null.</returns>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            foreach (var used in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<SimpleNameSyntax>().Where(n => n.Identifier.ValueText == Item))
            {
                if (used.FirstAncestorOrSelf<StatementSyntax>() is { } statement && before.IndexOf(statement.ToString(), StringComparison.Ordinal) >= 0) continue;
                if (model.GetSymbolInfo(used, token).Symbol?.ContainingType?.ToDisplayString() != "System.Windows.Forms.DataGridViewRow") continue;
                if (used.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is not { } declared || model.GetDeclaredSymbol(declared, token) is not INamedTypeSymbol type) continue;
                var grids = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.Type.ToDisplayString().TrimEnd('?') == Grid).ToList();

                // The grid at the beginning of "orderGrid.SelectedRows[0].DataBoundItem"; for "row.DataBoundItem" the only one there is.
                var chain = used.Ancestors().TakeWhile(a => a is ExpressionSyntax or ArgumentSyntax or BracketedArgumentListSyntax).SelectMany(a => a.DescendantNodesAndSelf()).OfType<IdentifierNameSyntax>().Where(n => n.SpanStart < used.SpanStart);
                var named = chain.Select(n => model.GetSymbolInfo(n, token).Symbol).OfType<IFieldSymbol>().FirstOrDefault(f => grids.Contains(f, SymbolEqualityComparer.Default));
                var grid = named ?? (grids.Count == 1 ? grids[0] : null);
                if (grid is null || grid.DeclaredAccessibility != Accessibility.Private) continue;

                var uses = type.DeclaringSyntaxReferences.SelectMany(r => r.GetSyntax(token).DescendantNodes()).OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == grid.Name).ToList();
                if (uses.Any(u => MayBind(Whole(u)))) continue;
                var added = uses.Select(u => Whole(u).Parent).OfType<MemberAccessExpressionSyntax>().Where(m => m.Name.Identifier.ValueText == "Rows")
                    .Select(m => m.Parent is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Add" } }, Parent: InvocationExpressionSyntax call } ? call : null).FirstOrDefault(c => c is not null);
                if (added is null) continue;
                var cells = added.ArgumentList.Arguments.Take(MaxCells).Select((a, i) => $"Cells[{i}].Value is {a}").ToList();
                return $"line {Line(used)}: {Item} is always null here. {grid.Name} has no DataSource, its rows are written with {grid.Name}.Rows.Add" +
                       $"{(added.SyntaxTree == model.SyntaxTree ? $" in line {Line(added)}" : "")}. " +
                       (cells.Count == 0 ? "Read the cells of the row instead." : $"Read the cell of the row that has what you need: {string.Join(", ", cells)}.");
            }

            return null;
        }

        /// <summary>"this.grid" for the name in it.</summary>
        static ExpressionSyntax Whole(IdentifierNameSyntax name) => name.Parent is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member && member.Name == name ? member : name;

        /// <summary>The grid is given a source, or is given to other code that may do it.</summary>
        static bool MayBind(ExpressionSyntax grid) => grid.Parent switch
        {
            MemberAccessExpressionSyntax member when member.Expression == grid => member.Name.Identifier.ValueText is "DataSource" or "DataBindings",
            ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } } => !call.Expression.ToString().EndsWith("Controls.Add", StringComparison.Ordinal),
            ArgumentSyntax or EqualsValueClauseSyntax or ReturnStatementSyntax or ArrowExpressionClauseSyntax => true,
            AssignmentExpressionSyntax assignment => assignment.Right == grid,
            _ => false,
        };

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
