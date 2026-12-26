using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Tools.Editing;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// An edit of InitializeComponent whose old_string is not in the file, and that only sets properties, connects events or puts a control on the window. An 8B model that wants one
    /// line more writes the whole block down from memory, with a size, a text or an order that the file does not have. It was refused, and sent the block again: 7 of 8 refused edits
    /// of designer files in the evaluation runs were like this. The order of these statements hardly matters, so what the edit changes can be written without the rest of it.
    /// </summary>
    static class DesignerLines
    {
        const int MaxWritten = 12;

        static readonly Regex LineBreaks = new(@"\s*\n\s*", RegexOptions.CultureInvariant);

        /// <returns>The new text of the file, the lines written with their numbers in it, and a statement of old_string that the file does not have. Null: this is another kind of edit.</returns>
        public static (string Text, IReadOnlyList<(int Line, string Code)> Written, string? Unknown)? Apply(string text, string oldText, string newText)
        {
            if (!DesignerGaps.MayHave(text) || DesignerGaps.InitOf(text) is not { Body: { Statements: { Count: > 0 } there } } init) return null;
            if (EditMatcher.LooksOverEscaped(oldText, text)) (oldText, newText) = (EditMatcher.Unescape(oldText), EditMatcher.Unescape(newText));
            if (Statements(oldText) is not { Count: > 0 } old || Statements(newText) is not { } now) return null;

            var gone = old.Select(Key).ToList();
            var added = now.Where(s => !gone.Remove(Key(s))).ToList();
            var targets = new HashSet<string>(added.Select(Target).OfType<string>(), StringComparer.Ordinal);
            if (added.Count == 0 || added.Count > MaxWritten || old.Where(s => gone.Contains(Key(s))).Any(s => Target(s) is not { } target || !targets.Contains(target))) return null;

            var has = new HashSet<string>(there.Select(Key), StringComparer.Ordinal);
            var fields = new HashSet<string>(init.Parent!.ChildNodes().OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables).Select(v => v.Identifier.ValueText), StringComparer.Ordinal);
            var changes = new List<(int At, int Length, string Before, string Code)>();
            foreach (var statement in added.Where(s => !has.Contains(Key(s))))
            {
                var code = LineBreaks.Replace(statement.ToString(), " ");
                StatementSyntax? after;
                if (statement.Expression is AssignmentExpressionSyntax set && Owner(set.Left) is { } owner)
                {
                    if (owner.Length == 0 && fields.Contains(((MemberAccessExpressionSyntax)set.Left).Name.Identifier.ValueText)) return null; // a new control: its other lines are needed too
                    var same = there.Where(s => Target(s) == Target(statement)).ToList();
                    if (same.Count > 1 || same.Count == 1 && !set.IsKind(SyntaxKind.SimpleAssignmentExpression)) return null;
                    if (same.Count == 1)
                    {
                        changes.Add((same[0].SpanStart, same[0].Span.Length, "", code));
                        continue;
                    }

                    after = there.LastOrDefault(s => s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax other } && Owner(other.Left) == owner &&
                                                     !(owner.Length == 0 && fields.Contains(((MemberAccessExpressionSyntax)other.Left).Name.Identifier.ValueText)));
                }
                else if (OnWindow(statement) is var (list, control))
                {
                    if (there.Any(s => OnWindow(s)?.Control == control) || !there.Any(s => s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: var made } } && made.ToString() == control)) return null;
                    after = there.LastOrDefault(s => OnWindow(s)?.List == list);
                }
                else
                {
                    return null;
                }

                if (after is null || text.IndexOf('\n', after.Span.End) is var end && end < 0) return null;
                int start = after.SpanStart == 0 ? 0 : text.LastIndexOf('\n', after.SpanStart - 1) + 1;
                var indent = text.Substring(start, after.SpanStart - start);
                if (indent.Trim().Length > 0) return null;
                changes.Add((end + 1, 0, indent, code + "\n"));
            }

            if (changes.Count == 0) return null;
            var result = new StringBuilder();
            var written = new List<(int, string)>();
            int from = 0;
            foreach (var (at, length, before, code) in changes.OrderBy(c => c.At))
            {
                if (at < from) return null;
                result.Append(text, from, at - from).Append(before);
                written.Add((result.ToString().Count(c => c == '\n') + 1, code.TrimEnd('\n')));
                result.Append(code);
                from = at + length;
            }

            return (result.Append(text, from, text.Length - from).ToString(), written, old.FirstOrDefault(s => !has.Contains(Key(s))) is { } unknown ? LineBreaks.Replace(unknown.ToString(), " ") : null);
        }

        /// <summary>What the model is told about it.</summary>
        public static string Note(string display, IReadOnlyList<(int Line, string Code)> written, string? unknown) =>
            $"\n[note] old_string is not in {display}: " + (unknown is null ? "its lines do not stand together there" : $"the file does not have {unknown}") +
            $". Only what the edit changes was written: {string.Join(" ", written.Select(w => $"line {w.Line}: {w.Code}"))} Everything else is as it was. Next time copy only the line beside the change.";

        /// <summary>The statements of a piece of InitializeComponent; null when it is not made of whole ones, or has others than expressions.</summary>
        static List<ExpressionStatementSyntax>? Statements(string piece)
        {
            var root = (CompilationUnitSyntax)CSharpStructure.Parse("class X\n{\nvoid M()\n{\n" + piece + "\n}\n}\n").GetRoot();
            if (root.ContainsDiagnostics || root.Members.Count != 1 || root.Members[0] is not ClassDeclarationSyntax { Members: { Count: 1 } members } || members[0] is not MethodDeclarationSyntax { Body: { } body }) return null;
            var statements = body.Statements.OfType<ExpressionStatementSyntax>().ToList();
            return statements.Count == body.Statements.Count ? statements : null;
        }

        static string Key(SyntaxNode node) => string.Join(" ", node.DescendantTokens().Select(t => t.Text));

        /// <summary>What a statement gives a value to, or the event it connects.</summary>
        static string? Target(StatementSyntax statement) => statement is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax set } && Owner(set.Left) is not null ? Key(set.Left) : null;

        /// <summary>"grid" of this.grid.Columns[0].Width, empty for a property of the window itself, null for anything else.</summary>
        static string? Owner(ExpressionSyntax target)
        {
            if (target is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }) return "";
            var inner = target;
            while (true)
            {
                switch (inner)
                {
                    case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: { Identifier: { ValueText: var name } } }: return name;
                    case MemberAccessExpressionSyntax member: inner = member.Expression; break;
                    case ElementAccessExpressionSyntax element: inner = element.Expression; break;
                    default: return null;
                }
            }
        }

        /// <summary>The two names of this.Controls.Add(this.okButton).</summary>
        static (string List, string Control)? OnWindow(StatementSyntax statement) =>
            statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Add" } }, Expression: var list }, ArgumentList: { Arguments: { Count: 1 } arguments } } } &&
            list.ToString().EndsWith("Controls", StringComparison.Ordinal) && arguments[0].Expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } control ? (Key(list), control.ToString()) : null;
    }
}
