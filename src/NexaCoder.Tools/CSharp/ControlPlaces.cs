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
        const int SameRow = 8;
        const int Slack = 2; // that much is not seen

        /// <summary>A line for each control that covers another one now and did not before.</summary>
        /// <param name="now">InitializeComponent with the change.</param>
        /// <param name="before">The same before the request, or null when the window is new.</param>
        public static IEnumerable<string> Covered(BlockSyntax now, BlockSyntax? before)
        {
            var (boxes, client) = Read(now);
            var old = before is null ? new Dictionary<string, Box>() : Read(before).Boxes;
            var told = new HashSet<string>(StringComparer.Ordinal);
            bool IsPlaced(Box b) => !old.TryGetValue(b.Name, out var was) || !was.IsAt(b);
            List<(int X, int Y)> Room(Box b, Box covered) => Free(b, covered, boxes.Values.Where(o => o != b && o.Parent == b.Parent).ToList(), b.Parent == "this" ? client : null);
            foreach (var placed in boxes.Values.Where(IsPlaced))
            {
                var box = placed;
                var covered = boxes.Values.Where(b => b != box && !told.Contains(b.Name) && b.Covers(box) && !(old.TryGetValue(b.Name, out var a) && old.TryGetValue(box.Name, out var c) && a.Covers(c))).ToList();
                if (covered.Count == 0) continue;
                told.Add(box.Name);
                var free = Room(box, covered[0]);
                if (free.Count == 0 && covered.Count == 1 && IsPlaced(covered[0]) && Room(covered[0], box) is { Count: > 0 } other) (box, covered[0], free) = (covered[0], box, other); // of two new ones, the one that has where to go
                yield return $"  {box} covers {string.Join(" and ", covered)}. " + (free.Count == 0 ? $"Change its Location in line {box.Line}, or make room for it." :
                    $"Free beside it: {string.Join(" or ", free.Select(p => $"this.{box.Name}.Location = new System.Drawing.Point({p.X}, {p.Y});"))} (line {box.Line})");
            }
        }

        /// <summary>
        /// An Anchor of None, and a property that is set again. An 8B model that was asked to let a grid grow with the window wrote "Set Anchor to fill available space" and
        /// AnchorStyles.None below it, four times one after the other.
        /// </summary>
        public static IEnumerable<string> Settings(BlockSyntax now, BlockSyntax? before)
        {
            var old = before is null ? new List<(string Target, string Value, int Line)>() : Set(before).ToList();
            foreach (var property in Set(now).GroupBy(s => s.Target, StringComparer.Ordinal))
            {
                var all = property.ToList();
                var had = old.Where(o => o.Target == property.Key).ToList();
                if (all.Count > 1 && had.Count <= 1)
                {
                    yield return $"  {property.Key} is set {all.Count} times, in lines {string.Join(", ", all.Select(s => s.Line))}, and only the last one counts. Keep one of them.";
                }

                var last = all[all.Count - 1];
                if (!property.Key.EndsWith(".Anchor", StringComparison.Ordinal) || !IsNone(last.Value) || had.Any(o => IsNone(o.Value))) continue;
                const string Style = "System.Windows.Forms.AnchorStyles.";
                yield return $"  {property.Key} in line {last.Line} is None: the control keeps its size and stays at no edge of the window. To let it grow with the window: " +
                             $"{property.Key} = {Style}Top | {Style}Bottom | {Style}Left | {Style}Right; To keep it at a corner, name only the two edges of that.";
            }

            static bool IsNone(string value) => value.EndsWith("AnchorStyles.None", StringComparison.Ordinal);

            static IEnumerable<(string Target, string Value, int Line)> Set(BlockSyntax init) =>
                init.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression).OfType<AssignmentExpressionSyntax>()
                    .Where(a => a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is MemberAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } })
                    .Select(a => (a.Left.ToString(), a.Right.ToString(), a.GetLocation().GetLineSpan().StartLinePosition.Line + 1));
        }

        /// <summary>
        /// A control that was given Dock = Fill and has others beside it: it takes their place as well, and they stand on top of it. An 8B model that was asked to let a grid grow with
        /// the window wrote that: the last rows of the grid were behind the sum, the state and two buttons, and neither the build nor a test of the sizes says so.
        /// </summary>
        public static IEnumerable<string> Filled(BlockSyntax now, BlockSyntax? before)
        {
            const string Style = "System.Windows.Forms.AnchorStyles.";
            var had = before is null ? new Dictionary<string, int>() : Fills(before);
            var fills = Fills(now);
            var boxes = Read(now, withFilled: true).Boxes;
            foreach (var fill in fills.Where(f => !had.ContainsKey(f.Key)))
            {
                if (!boxes.TryGetValue(fill.Key, out var box) || box.Width == 1) continue;
                var beside = boxes.Values.Where(b => b.Parent == box.Parent && !fills.ContainsKey(b.Name) && !b.Covers(box)).Select(b => b.Name).ToList(); // one that was on it before is meant to be
                if (beside.Count == 0) continue;
                yield return $"  Dock = Fill in line {fill.Value} lets {box.Name} take all of {(box.Parent == "this" ? "the window" : box.Parent)}: {string.Join(", ", beside)} {(beside.Count == 1 ? "stands" : "stand")} on top of it and {(beside.Count == 1 ? "hides" : "hide")} a part. " +
                             $"To let it grow and leave them their room, take that line out and have this.{box.Name}.Anchor = {Style}Top | {Style}Bottom | {Style}Left | {Style}Right;";
            }

            static Dictionary<string, int> Fills(BlockSyntax init) =>
                init.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression).OfType<AssignmentExpressionSyntax>()
                    .Where(a => a.Left is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Dock" } }, Expression: var of } && Field(of) is not null)
                    .GroupBy(a => Field(((MemberAccessExpressionSyntax)a.Left).Expression)!, StringComparer.Ordinal).Where(g => g.Last().Right.ToString().EndsWith("DockStyle.Fill", StringComparison.Ordinal))
                    .ToDictionary(g => g.Key, g => g.Last().GetLocation().GetLineSpan().StartLinePosition.Line + 1, StringComparer.Ordinal);
        }

        /// <summary>
        /// Where a control fits: in the row of the one that it covers, with the gap that the controls there have, or above and below it. A label that hangs into the box
        /// below it is meant to be above, a button at the height of another one beside it: the rest is only named when there is no such place.
        /// </summary>
        static List<(int X, int Y)> Free(Box box, Box covered, IReadOnlyList<Box> others, (int Width, int Height)? client)
        {
            var row = others.Where(b => b.Y == covered.Y).OrderBy(b => b.X).ToList();
            var gaps = row.Zip(row.Skip(1), (a, b) => b.X - a.X - a.Width).Where(g => g > 0).ToList();
            int gap = gaps.Count > 0 ? Math.Min(gaps.Min(), 2 * UsualGap) : UsualGap;
            bool beside = Math.Abs(box.Y - covered.Y) <= SameRow;
            var free = row.SelectMany(b => new[] { b.X - gap - box.Width, b.X + b.Width + gap }).Select(x => (X: x, Y: covered.Y))
                .Concat(new[] { (X: box.X, Y: covered.Y - box.Height), (X: box.X, Y: covered.Y + covered.Height + UsualGap) }).Distinct()
                .Where(p => p.X >= 0 && p.Y >= 0 && (client is null || (p.X + box.Width <= client.Value.Width && p.Y + box.Height <= client.Value.Height)))
                .Where(p => !others.Any(b => b.Covers(box with { X = p.X, Y = p.Y })))
                .OrderBy(p => Math.Abs(p.X - box.X) + Math.Abs(p.Y - box.Y)).ToLookup(p => (p.Y == covered.Y) == beside);
            return free[free.Contains(true)].Take(beside ? MaxFree : 1).ToList();
        }

        /// <param name="withFilled">Controls with Dock = Fill too, at the place that they have without it.</param>
        static (Dictionary<string, Box> Boxes, (int, int)? Client) Read(BlockSyntax init, bool withFilled = false)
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
                    case "Dock" when !right.ToString().EndsWith(".None", StringComparison.Ordinal) && !(withFilled && right.ToString().EndsWith(".Fill", StringComparison.Ordinal)): skipped.Add(control); break;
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
            public bool Covers(Box other)
            {
                int slack = Width == 1 || other.Width == 1 ? 0 : Slack;
                return Parent == other.Parent && Math.Min(X + Width, other.X + other.Width) - Math.Max(X, other.X) > slack && Math.Min(Y + Height, other.Y + other.Height) - Math.Max(Y, other.Y) > slack;
            }

            public bool IsAt(Box other) => (Parent, X, Y, Width, Height) == (other.Parent, other.X, other.Y, other.Width, other.Height);

            public override string ToString() => Width == 1 ? $"{Name} at ({X}, {Y})" : $"{Name} at ({X}, {Y}) with {Width} x {Height}";
        }
    }
}
