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
    /// What a change of a Windows Forms window leaves half done and the build does not notice. An 8B model that was asked for a button declared it, set its place, text and
    /// event, and never made it: the build passed with a warning, and the window did not open any more. In the next run it was made, and was not on the window.
    /// </summary>
    static class DesignerGaps
    {
        const string Init = "InitializeComponent";
        const int MaxShown = 6;

        /// <summary>Both parts of a window have the name: one declares the method, the other calls it.</summary>
        public static bool MayHave(string text) => text.IndexOf(Init, StringComparison.Ordinal) >= 0;

        /// <summary>The method that sets up the window, in the text of its file; null when it is not there.</summary>
        public static MethodDeclarationSyntax? InitOf(string text) =>
            CSharpStructure.Parse(text).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.ValueText == Init && m.Body is not null);

        /// <summary>What to tell the model, or null.</summary>
        /// <param name="original">A file before the request: null when the request did not change it, empty for a new one.</param>
        public static string? Find(SemanticModel model, Func<string, string?> original, CancellationToken token)
        {
            foreach (var declared in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(declared, token) is not INamedTypeSymbol type) continue;
                var parts = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).OfType<ClassDeclarationSyntax>().ToList();
                var init = parts.SelectMany(p => p.Members.OfType<MethodDeclarationSyntax>()).FirstOrDefault(m => m.Identifier.ValueText == Init && m.Body is not null);
                if (init is null) continue;
                var now = new Window(parts);
                var before = new Window(parts.SelectMany(p => original(p.SyntaxTree.FilePath) is { } old ? In(old, type.Name, token) : new[] { p }).ToList());
                var lines = Missing(type, now, before, init).ToList();
                var first = original(init.SyntaxTree.FilePath);
                if (first is not null)
                {
                    var old = In(first, type.Name, token).SelectMany(c => c.Members.OfType<MethodDeclarationSyntax>()).FirstOrDefault(m => m.Identifier.ValueText == Init)?.Body;
                    lines.AddRange(ControlPlaces.Covered(init.Body!, old));
                    lines.AddRange(ControlPlaces.Settings(init.Body!, old));
                    lines.AddRange(ControlPlaces.Filled(init.Body!, old));
                }

                if (lines.Count == 0) continue;
                return $"the build does not tell, but this is still to do in {Path.GetFileName(init.SyntaxTree.FilePath)}:\n" + string.Join("\n", lines.Take(MaxShown)) +
                       (lines.Count > MaxShown ? $"\n  ... and {lines.Count - MaxShown} more" : "");
            }

            return null;
        }

        /// <summary>
        /// The text of a designer file that is about to be written, with the lines a new control lacks: the one that makes it, and the one that puts it on the window. Told
        /// twelve times "after line 28: this.deleteButton = new System.Windows.Forms.Button();", an 8B model turned two other lines about until its time was over.
        /// Only for a field that the request added to this file and that InitializeComponent uses already: before that the model may be about to write them.
        /// </summary>
        /// <param name="original">The file before the request.</param>
        /// <returns>The lines that were added, with their numbers in the new text.</returns>
        public static (string Text, IReadOnlyList<(int Line, string Name, string Code)> Added) Complete(SemanticModel model, string text, string original, CancellationToken token)
        {
            var none = (text, (IReadOnlyList<(int, string, string)>)Array.Empty<(int, string, string)>());
            var init = model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.ValueText == Init && m.Body is not null);
            if (init?.Parent is not ClassDeclarationSyntax declared || model.GetDeclaredSymbol(declared, token) is not INamedTypeSymbol type) return none;
            var now = new Window(type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).OfType<ClassDeclarationSyntax>().ToList());
            var known = new HashSet<string>(CSharpStructure.Parse(original).GetRoot(token).DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText), StringComparer.Ordinal);
            var (made, added) = Blocks(init, now);
            var lines = new List<(int At, string Name, string Code)>();
            foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(f => !known.Contains(f.Name) && f.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == model.SyntaxTree)))
            {
                if (Component(field, now) is not { } kind) continue;
                var first = init.Body!.Statements.FirstOrDefault(s => s.DescendantNodes().OfType<IdentifierNameSyntax>().Any(n => n.Identifier.ValueText == field.Name));
                if (first is null) continue;
                if (!now.Made.Contains(field.Name) && kind.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public))
                {
                    int at = made is not null && made.SpanStart < first.SpanStart ? text.IndexOf('\n', made.Span.End) + 1 : LineStart(text, first);
                    lines.Add((at, field.Name, $"this.{field.Name} = new {now.Fields[field.Name]}();"));
                }

                // The place on the window comes last: not before a property is set.
                bool isSet = init.Body.Statements.Any(s => s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax property } } && Name(property.Expression) == field.Name);
                if (isSet && added is not null && !now.HasPanels && !now.Used.Contains(field.Name) && GoesOnWindow(kind)) lines.Add((LineStart(text, added), field.Name, $"this.Controls.Add(this.{field.Name});"));
            }

            if (lines.Count == 0 || LineStart(text, init.Body!.Statements[0]) is var start && text.Substring(start, init.Body.Statements[0].SpanStart - start) is var indent && indent.Trim().Length > 0) return none;
            var done = new List<(int, string, string)>();
            var result = new System.Text.StringBuilder();
            int from = 0;
            foreach (var (at, name, code) in lines.OrderBy(l => l.At))
            {
                result.Append(text, from, at - from);
                from = at;
                done.Add((result.ToString().Count(c => c == '\n') + 1, name, code));
                result.Append(indent).Append(code).Append('\n');
            }

            return (result.Append(text, from, text.Length - from).ToString(), done);
        }

        /// <summary>
        /// A line that makes a control or puts it on the window, and that an edit writes although it is there: it is left out. The second "new" would be another
        /// control, without the name, the place and the text that the first one was given.
        /// </summary>
        /// <returns>Null when there is no such line.</returns>
        public static (string Text, string LeftOut)? Once(string original, string updated)
        {
            if (!MayHave(updated) || !MayHave(original)) return null;
            var before = Single(original).ToLookup(s => s.ToString());
            var twice = Single(updated).GroupBy(s => s.ToString()).Where(g => g.Count() > 1 && before[g.Key].Count() == 1).ToList();
            var text = updated;
            foreach (var again in twice.SelectMany(g => g.Skip(1)).OrderByDescending(s => s.SpanStart))
            {
                int start = LineStart(text, again), end = text.IndexOf('\n', again.Span.End);
                if (end < 0 || text.Substring(start, again.SpanStart - start).Trim().Length > 0 || text.Substring(again.Span.End, end - again.Span.End).Trim().Length > 0) return null;
                text = text.Remove(start, end + 1 - start);
            }

            return twice.Count == 0 ? null : (text, string.Join(" ", twice.Select(g => g.Key)));
        }

        /// <summary>this.x = new T(); and this.Controls.Add(this.x);</summary>
        static IEnumerable<StatementSyntax> Single(string text) =>
            CSharpStructure.Parse(text).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == Init && m.Body is not null).SelectMany(m => m.Body!.Statements).Where(s =>
                s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Right: ObjectCreationExpressionSyntax { Initializer: null } } assignment } && Name(assignment.Left) is not null ||
                s is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } } } call } && call.Expression.ToString() is "this.Controls.Add" or "Controls.Add");

        static int LineStart(string text, SyntaxNode node) => node.SpanStart == 0 ? 0 : text.LastIndexOf('\n', node.SpanStart - 1) + 1;

        /// <summary>The last of the statements at the top that make the controls, and the first that puts one on the window.</summary>
        static (StatementSyntax? Made, StatementSyntax? Added) Blocks(MethodDeclarationSyntax init, Window now)
        {
            var statements = init.Body!.Statements;
            bool Makes(StatementSyntax s) => s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Right: ObjectCreationExpressionSyntax } assignment } && Name(assignment.Left) is { } name && now.Fields.ContainsKey(name);
            return (statements.SkipWhile(s => !Makes(s)).TakeWhile(Makes).LastOrDefault(),
                statements.FirstOrDefault(s => s is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call } && call.Expression.ToString() is "this.Controls.Add" or "Controls.Add"));
        }

        /// <summary>The type of a field that is a control, a timer or the like; null when it is something else.</summary>
        static INamedTypeSymbol? Component(IFieldSymbol field, Window now) =>
            now.Fields.ContainsKey(field.Name) && field.Type is INamedTypeSymbol { IsAbstract: false, TypeKind: TypeKind.Class } kind && kind.AllInterfaces.Any(i => i.ToDisplayString() == "System.ComponentModel.IComponent") ? kind : null;

        static bool GoesOnWindow(INamedTypeSymbol kind) =>
            Bases(kind).Any(b => b == "System.Windows.Forms.Control") && !Bases(kind).Any(b => b is "System.Windows.Forms.Form" or "System.Windows.Forms.ToolStripDropDown");

        static IEnumerable<string> Missing(INamedTypeSymbol type, Window now, Window before, MethodDeclarationSyntax init)
        {
            var statements = init.Body!.Statements;
            var (made, added) = Blocks(init, now);
            foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
            {
                if (Component(field, now) is not { } kind) continue;
                var written = now.Fields[field.Name];
                if (!now.Made.Contains(field.Name) && !before.IsOpen(field.Name, before.Made))
                {
                    yield return $"  {field.Name} is null when the window opens, because nothing makes it. {Place("After", made)}: this.{field.Name} = new {written}();";
                }

                if (!now.Used.Contains(field.Name) && !before.IsOpen(field.Name, before.Used) && GoesOnWindow(kind))
                {
                    yield return $"  {field.Name} is not on the window. {Place("Before", added)}: this.Controls.Add(this.{field.Name});" + (now.HasPanels ? " Or add it to the panel it belongs to." : "");
                }
            }

            foreach (var name in now.Handlers.Where(h => !now.Names.Contains(h) && !(before.Handlers.Contains(h) && !before.Names.Contains(h))))
            {
                int at = name.LastIndexOf('_');
                var sender = name.Substring(0, at);
                var from = sender == type.Name ? type : type.GetMembers(sender).OfType<IFieldSymbol>().FirstOrDefault()?.Type;
                if (from is null || Events(from).FirstOrDefault(e => e.Name == name.Substring(at + 1)) is not { } sent) continue;
                var target = sender == type.Name ? "this" : "this." + sender;
                var last = statements.LastOrDefault(s => s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax left } } && left.Expression.ToString() == target);
                yield return $"  Nothing calls {name}. {Place("After", last)}: {target}.{sent.Name} += new {sent.Type.ToDisplayString().TrimEnd('?')}(this.{name});";
            }
        }

        static string Place(string where, StatementSyntax? statement) =>
            statement is null ? "In " + Init : $"{where} line {statement.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";

        static IEnumerable<string> Bases(ITypeSymbol type)
        {
            for (ITypeSymbol? t = type; t is not null; t = t.BaseType) yield return t.ToDisplayString();
        }

        static IEnumerable<IEventSymbol> Events(ITypeSymbol type)
        {
            for (ITypeSymbol? t = type; t is not null; t = t.BaseType)
            {
                foreach (var e in t.GetMembers().OfType<IEventSymbol>()) yield return e;
            }
        }

        static IEnumerable<ClassDeclarationSyntax> In(string text, string type, CancellationToken token) =>
            CSharpStructure.Parse(text).GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => c.Identifier.ValueText == type);

        /// <summary>The field of "name" or "this.name".</summary>
        static string? Name(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax name => name.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
            _ => null,
        };

        /// <summary>All parts of a window, by the names in them.</summary>
        sealed class Window
        {
            /// <summary>The fields, with their types as written.</summary>
            public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);

            /// <summary>What a value is given to.</summary>
            public HashSet<string> Made { get; } = new(StringComparer.Ordinal);

            /// <summary>What is given to something: an argument, the element of a list, the value of a property.</summary>
            public HashSet<string> Used { get; } = new(StringComparer.Ordinal);

            /// <summary>Methods that look like the handler of an event: okButton_Click(object, EventArgs).</summary>
            public HashSet<string> Handlers { get; } = new(StringComparer.Ordinal);

            /// <summary>Every name that is used anywhere.</summary>
            public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

            public bool HasPanels { get; }

            public Window(IReadOnlyList<ClassDeclarationSyntax> parts)
            {
                foreach (var node in parts.SelectMany(p => p.DescendantNodes()))
                {
                    switch (node)
                    {
                        case FieldDeclarationSyntax field:
                            foreach (var variable in field.Declaration.Variables)
                            {
                                Fields[variable.Identifier.ValueText] = field.Declaration.Type.ToString().TrimEnd('?');
                                if (variable.Initializer is not null) Made.Add(variable.Identifier.ValueText);
                            }

                            break;
                        case AssignmentExpressionSyntax assignment:
                            if (Name(assignment.Left) is { } made) Made.Add(made);
                            if (Name(assignment.Right) is { } right) Used.Add(right);
                            break;
                        case ArgumentSyntax argument:
                            if (Name(argument.Expression) is not { } given) break;
                            Used.Add(given);
                            if (!argument.RefKindKeyword.IsKind(SyntaxKind.None)) Made.Add(given);
                            break;
                        case InitializerExpressionSyntax list:
                            Used.UnionWith(list.Expressions.Select(Name).OfType<string>());
                            break;
                        case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Add" or "AddRange" } } } add }:
                            var to = add.Expression.ToString();
                            if (to.EndsWith(".Controls", StringComparison.Ordinal) && to != "this.Controls") HasPanels = true;
                            break;
                        case MethodDeclarationSyntax { ParameterList: { Parameters: { Count: 2 } parameters }, Identifier: { ValueText: { } name } } when
                            name.LastIndexOf('_') > 0 && parameters[1].Type?.ToString().EndsWith("EventArgs", StringComparison.Ordinal) == true:
                            Handlers.Add(name);
                            break;
                        case IdentifierNameSyntax used:
                            Names.Add(used.Identifier.ValueText);
                            break;
                    }
                }
            }

            /// <summary>Whether a field was there and had this gap already: then it is not of this request.</summary>
            public bool IsOpen(string field, HashSet<string> closed) => Fields.ContainsKey(field) && !closed.Contains(field);
        }
    }
}
