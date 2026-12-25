using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Controls of a Windows Forms window that cover each other. An 8B model that was asked for a button to the left of another one copied that one with its Location: the
    /// build passed, the button worked, and one of the two could not be seen. Only what InitializeComponent says in numbers, and only what a request placed or moved.
    /// </summary>
    static class ControlPlaces
    {
        const int UsualGap = 6;
        const int MaxFree = 2;

        /// <summary>A line for each control that covers another one now and did not before.</summary>
        /// <param name="now">InitializeComponent with the change.</param>
        /// <param name="before">The same before the request, or null when the window is new.</param>
        public static IEnumerable<string> Covered(BlockSyntax now, BlockSyntax? before)
        {
            var (boxes, client) = Read(now);
            var old = before is null ? new Dictionary<string, Box>() : Read(before).Boxes;
            var told = new HashSet<string>(StringComparer.Ordinal);
            foreach (var box in boxes.Values.Where(b => !old.TryGetValue(b.Name, out var was) || !was.IsAt(b)))
            {
                var covered = boxes.Values.Where(b => b != box && !told.Contains(b.Name) && b.Covers(box) && !(old.TryGetValue(b.Name, out var a) && old.TryGetValue(box.Name, out var c) && a.Covers(c))).ToList();
                if (covered.Count == 0) continue;
                told.Add(box.Name);
                var free = Free(box, covered[0], boxes.Values.Where(b => b != box && b.Parent == box.Parent).ToList(), box.Parent == "this" ? client : null);
                yield return $"  {box} covers {string.Join(" and ", covered)}. " + (free.Count == 0 ? $"Change its Location in line {box.Line}, or make room for it." :
                    $"Free in that row: {string.Join(" or ", free.Select(x => $"this.{box.Name}.Location = new System.Drawing.Point({x}, {covered[0].Y});"))} (line {box.Line})");
            }
        }

        /// <summary>Where a control fits beside the others of a row, with the gap that they have, nearest first.</summary>
        static List<int> Free(Box box, Box covered, IReadOnlyList<Box> others, (int Width, int Height)? client)
        {
            var row = others.Where(b => b.Y == covered.Y).OrderBy(b => b.X).ToList();
            var gaps = row.Zip(row.Skip(1), (a, b) => b.X - a.X - a.Width).Where(g => g > 0).ToList();
            int gap = gaps.Count > 0 ? Math.Min(gaps.Min(), 2 * UsualGap) : UsualGap;
            return row.SelectMany(b => new[] { b.X - gap - box.Width, b.X + b.Width + gap }).Distinct()
                .Where(x => x >= 0 && (client is null || (x + box.Width <= client.Value.Width && covered.Y + box.Height <= client.Value.Height)))
                .Where(x => !others.Any(b => b.Covers(box with { X = x, Y = covered.Y })))
                .OrderBy(x => Math.Abs(x - box.X)).Take(MaxFree).ToList();
        }

        static (Dictionary<string, Box> Boxes, (int, int)? Client) Read(BlockSyntax init)
        {
            var places = new Dictionary<string, (int X, int Y, int Line)>(StringComparer.Ordinal);
            var sizes = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
            var parents = new Dictionary<string, string>(StringComparer.Ordinal);
            var types = new Dictionary<string, string>(StringComparer.Ordinal);
            var skipped = new HashSet<string>(StringComparer.Ordinal);
            var grows = new HashSet<string>(StringComparer.Ordinal);
            (int, int)? client = null;
            foreach (var expression in init.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression))
            {
                if (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Add" or "AddRange" } }, Expression: var list } } call && Parent(list) is { } parent)
                {
                    foreach (var name in call.ArgumentList.Arguments.Take(1).SelectMany(a => a.Expression.DescendantNodesAndSelf()).OfType<ExpressionSyntax>().Select(Field).OfType<string>()) parents[name] = parent;
                    continue;
                }

                if (expression is not AssignmentExpressionSyntax { Left: var left, Right: var right }) continue;
                if (left is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: { Identifier: { ValueText: "ClientSize" } } }) client = Pair(right) ?? client;
                if (Field(left) is { } made && right is ObjectCreationExpressionSyntax creation) types[made] = creation.Type.ToString().Split('.').Last();
                if (left is not MemberAccessExpressionSyntax { Expression: var of, Name: { Identifier: { ValueText: var property } } } || Field(of) is not { } control) continue;
                switch (property)
                {
                    case "Location" when Pair(right) is { } at: places[control] = (at.Item1, at.Item2, left.GetLocation().GetLineSpan().StartLinePosition.Line + 1); break;
                    case "Size" when Pair(right) is { } size: sizes[control] = size; break;
                    case "AutoSize" when right.IsKind(SyntaxKind.TrueLiteralExpression): grows.Add(control); break;
                    case "Visible" when right.IsKind(SyntaxKind.FalseLiteralExpression): skipped.Add(control); break; // one of two is shown at a time
                    case "Dock" when !right.ToString().EndsWith(".None", StringComparison.Ordinal): skipped.Add(control); break;
                }
            }

            string Type(string name) => types.TryGetValue(name, out var type) ? type : "";
            var boxes = new Dictionary<string, Box>(StringComparer.Ordinal);
            foreach (var place in places)
            {
                var name = place.Key;
                if (skipped.Contains(name) || !parents.TryGetValue(name, out var parent) || Type(parent).EndsWith("LayoutPanel", StringComparison.Ordinal)) continue; // a layout panel does not ask for the Location
                if (Type(name) is "PictureBox" or "Panel" or "GroupBox") continue; // may be meant to be behind others
                // The size of a control that sizes itself is not the one in the file: only its corner is sure.
                var (width, height) = !grows.Contains(name) && sizes.TryGetValue(name, out var size) ? size : (1, 1);
                boxes[name] = new Box(name, parent, place.Value.X, place.Value.Y, width, height, place.Value.Line);
            }

            return (boxes, client);
        }

        /// <summary>What "x.Controls" belongs to: "this" for the window.</summary>
        static string? Parent(ExpressionSyntax list) => list switch
        {
            IdentifierNameSyntax { Identifier: { ValueText: "Controls" } } => "this",
            MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Controls" } }, Expression: var owner } => owner is ThisExpressionSyntax ? "this" : Field(owner) ?? owner.ToString(),
            _ => null,
        };

        static string? Field(ExpressionSyntax expression) => expression switch
        {
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax { Parent: not MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } and not TypeSyntax } name => name.Identifier.ValueText,
            _ => null,
        };

        /// <summary>The two numbers of "new System.Drawing.Point(12, 34)".</summary>
        static (int, int)? Pair(ExpressionSyntax value) =>
            value is ObjectCreationExpressionSyntax { ArgumentList: { Arguments: { Count: 2 } two } } && Number(two[0].Expression) is { } first && Number(two[1].Expression) is { } second ? (first, second) : null;

        static int? Number(ExpressionSyntax value) => int.TryParse(value.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

        sealed record Box(string Name, string Parent, int X, int Y, int Width, int Height, int Line)
        {
            public bool Covers(Box other) => Parent == other.Parent && X < other.X + other.Width && other.X < X + Width && Y < other.Y + other.Height && other.Y < Y + Height;

            public bool IsAt(Box other) => (Parent, X, Y, Width, Height) == (other.Parent, other.X, other.Y, other.Width, other.Height);

            public override string ToString() => Width == 1 ? $"{Name} at ({X}, {Y})" : $"{Name} at ({X}, {Y}) with {Width} x {Height}";
        }
    }
}
