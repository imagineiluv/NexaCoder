using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Files.Sqlite;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools.Editing;
using NexaCoder.Tools.Excel;
using NexaCoder.Tools.Sqlite;
using NexaCoder.Tools.Word;

namespace NexaCoder.Tools
{
    public sealed class EditTool : ITool
    {
        readonly SemanticEditCheck? _semantic;
        readonly SymbolIndex? _index;

        /// <param name="index">To say where else a property is set; null: it is not looked for.</param>
        public EditTool(SemanticEditCheck? semantic = null, SymbolIndex? index = null)
        {
            _semantic = semantic;
            _index = index;
        }

        public string Name => "edit";

        public string Description =>
            "Replace text in a file. old_string must match the file (copy it from read output without the line-number prefix) " +
            "and be unique unless replace_all is true. Read the file first. To create a file use write.";

        public bool IsReadOnly => false;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("File to edit."), true),
            ("old_string", Schema.String("Exact text to replace, with enough surrounding lines to be unique."), true),
            ("new_string", Schema.String("Replacement text."), true),
            ("replace_all", Schema.Boolean("Replace every occurrence of old_string."), false),
            ("near_line", Schema.Integer("When old_string occurs more than once: change only the one closest to this line."), false));

        public string Summarize(ToolArgs args) => $"edit {args.GetString("path")}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var full = context.ResolvePath(args.RequireString("path"));
            var display = context.Display(full);
            if (!PathUtil.IsSafePath(full)) return ToolResult.Error("Unsafe path: links/reparse points and unverifiable paths are blocked.");
            if (Workbook.IsWorkbook(full)) return ToolResult.Error(WorkbookText.CannotWrite(display));
            if (WordText.IsDocument(full)) return ToolResult.Error(WordText.CannotWrite(display));
            if (SqliteFile.IsDatabase(full)) return ToolResult.Error(DatabaseText.CannotWrite(display));
            var oldText = FileWriter.Normalize(args.GetString("old_string") ?? "");
            var newText = FileWriter.Normalize(args.GetString("new_string") ?? throw new ToolArgException("Missing required parameter 'new_string'."));

            if (oldText.Length == 0)
            {
                if (File.Exists(full)) return ToolResult.Error("old_string is empty. Give the exact text to replace, or use write to replace the whole file.");
                return await FileWriter.CreateAsync(context, full, newText, cancellationToken, _semantic);
            }

            if (context.Refused(full) is { } draft) return await FileWriter.CorrectRefusedAsync(context, full, draft, oldText, newText, args, _semantic, cancellationToken);
            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist. Use write to create it.{ToolHelpers.SuggestSimilar(full, context)}");
            if (oldText == newText && await SentTwice.ReplaceAsync(context, full, newText, _semantic, cancellationToken) is { } replaced) return replaced;
            if (oldText == newText) return await FileWriter.UnchangedAsync(context, "old_string and new_string are identical", full, _semantic, cancellationToken, oldText);
            if (context.Tracker.CheckBeforeWrite(full, display) is { } stale) return await Unread.RefuseAsync(context, full, stale, cancellationToken);

            var file = TextFile.Read(full);
            var match = EditMatcher.Find(file.Text, oldText, newText, args.GetBool("replace_all"), args.GetInt("near_line"));
            if (match.Error is not null && match.Spans.Count == 0 && SyntaxChecker.IsCSharp(full) && QuoteRuns.Meant(oldText) is { } meant &&
                EditMatcher.Find(file.Text, meant, QuoteRuns.Meant(newText) ?? newText, args.GetBool("replace_all"), args.GetInt("near_line")) is { Error: null } inFile) match = inFile;
            if (match.Error is not null && match.Spans.Count == 0 && !args.GetBool("replace_all") && FileLines.Correct(file.Text, oldText, newText) is { } right)
            {
                var made = await ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = display, ["old_string"] = right.Old, ["new_string"] = right.New }), context, cancellationToken);
                if (context.Previews is null && !made.IsError) context.Stats.Count(AgentStats.EditFileLines);
                return made with { Output = made.Output.TrimEnd('\n') + FileLines.Note(display, right.Kept) };
            }

            if (match.Error is not null && match.Spans.Count == 0 && SyntaxChecker.IsCSharp(full) && context.Config.Agent.AutoUsing && ModelProfile.For(context.Config) == ModelProfile.Small &&
                DesignerLines.Apply(file.Text, oldText, newText) is { } lines)
            {
                if (context.Previews is null) context.Stats.Count(AgentStats.EditDesignerLines);
                var made = await FileWriter.ApplyChangeAsync(context, full, file, lines.Text, "only what the edit changes", cancellationToken, _semantic);
                return made.IsError ? made : made with { Output = made.Output.TrimEnd('\n') + DesignerLines.Note(display, lines.Written, lines.Unknown) };
            }

            if (match.Error is not null)
            {
                context.Stats.Count(match.Spans.Count > 1 ? AgentStats.EditAmbiguous : AgentStats.EditNotFound);
                if (match.Spans.Count == 0 && AlreadyMade(file.Text, newText, display) is { } made)
                {
                    context.Stats.Count(AgentStats.EditAlreadyMade);
                    return ToolResult.Error(await FileWriter.ErrorsNowAsync(context, full, _semantic, cancellationToken) is { } errors
                        ? $"{made} Do not send it again. {display} does not compile yet:\n{errors}\nChange the code of these lines now."
                        : made + " If it did not work, make another change: copy old_string from the file as it is now.");
                }

                if (match.Spans.Count == 0 && ChecksSyntax(context, full, file.Text) && SyntaxChecker.IsCSharp(full) && EditMatcher.DespiteBrackets(file.Text, oldText, newText, t => SyntaxChecker.NewErrors(file.Text, t).Count == 0) is { } near)
                {
                    context.Stats.Count(AgentStats.EditMatchPrefix + "brackets");
                    return await FileWriter.ApplyChangeAsync(context, full, file, near, "old_string differed from the file in a bracket only; the brackets of the file were kept", cancellationToken, _semantic);
                }

                if (match.Spans.Count == 0 && await Task.Run(() => OtherFiles.Find(context, full, oldText, cancellationToken), cancellationToken) is { } elsewhere)
                {
                    context.Stats.Count(AgentStats.EditOtherFile);
                    return ToolResult.Error(elsewhere);
                }

                return ToolResult.Error(match.Error);
            }

            context.Stats.Count(AgentStats.EditMatchPrefix + match.Strategy);
            var updated = EditMatcher.Apply(file.Text, match);
            var detail = match.Strategy == "exact" ? null : $"matched by {match.Strategy}";
            if (match.ChosenLine is int chosen) detail = (detail is null ? "" : detail + ", ") + $"the occurrence at line {chosen}";
            if (match.Spans.Count > 1) detail = (detail is null ? "" : detail + ", ") + $"{match.Spans.Count} occurrences";
            if (ChecksSyntax(context, full, file.Text) && SyntaxChecker.NewErrors(full, file.Text, updated).Count > 0)
            {
                bool Valid(string text) => SyntaxChecker.NewErrors(full, file.Text, text).Count == 0;
                if (EditMatcher.WithoutRepeatedLines(file.Text, match, Valid) is { } once)
                {
                    updated = once;
                    detail = (detail is null ? "" : detail + ", ") + "lines of new_string that stand next to old_string in the file already were not repeated";
                }
                else if ((!SyntaxChecker.IsCSharp(full) || ClosingBraces.Repair(updated) is null) &&
                         EditMatcher.WithClosingLines(file.Text, match, t => Valid(t) && (!SyntaxChecker.IsCSharp(full) || ClosingBraces.IsLaidOut(t))) is { } closed)
                {
                    if (context.Previews is null) context.Stats.Count(AgentStats.EditClosingKept);
                    updated = closed;
                    detail = (detail is null ? "" : detail + ", ") + "the closing lines at the end of old_string, which new_string left out, were kept";
                }
            }

            var kept = args.GetBool("replace_all") ? null : KeptTests.Keep(context, full, file.Text, updated);
            if (kept is not null) updated = kept.Value.Text;
            if (await ElisionGuard.CheckUsesAsync(context, args, _semantic, full, file.Text, updated, oldText + "\n" + newText, cancellationToken) is { } used) return ToolResult.Error(used);
            var result = await FileWriter.ApplyChangeAsync(context, full, file, updated, detail, cancellationToken, _semantic);
            if (kept is not null && !result.IsError) result = result with { Output = result.Output.TrimEnd('\n') + kept.Value.Note };
            return await ToolHelpers.WithSettersAsync(result, _index, context, full, file.Text, updated, cancellationToken);
        }

        static bool ChecksSyntax(ToolContext context, string full, string text) =>
            !string.Equals(context.Config.Agent.SyntaxCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase) && SyntaxChecker.Checks(full, text);

        /// <summary>
        /// A model that saw an error after its edit often sends the same edit once more. What it wants to replace is gone then,
        /// and what it wants to write is there.
        /// </summary>
        static string? AlreadyMade(string text, string newText, string display)
        {
            if (EditMatcher.LongestLine(newText).Length < OtherFiles.MinLine) return null;
            var match = EditMatcher.Find(text, newText, newText, replaceAll: true);
            if (match.Error is not null || match.Spans.Count == 0) return null;
            return $"This edit is made already: new_string is in {display} at line {EditMatcher.LineNumberAt(text, match.Spans[0].Start)}, and old_string is gone.";
        }
    }

    public sealed class WriteTool : ITool
    {
        readonly SemanticEditCheck? _semantic;

        internal const string OnlyAdd = "Call edit with this old_string";

        public WriteTool(SemanticEditCheck? semantic = null) => _semantic = semantic;

        public string Name => "write";

        public string Description =>
            "Create a file, or replace the whole content of an existing file (read it first). " +
            "Prefer edit or replace_symbol for changes to existing files.";

        public bool IsReadOnly => false;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("File to write."), true),
            ("content", Schema.String("Complete file content."), true),
            (ElisionGuard.ConfirmArgument, Schema.Boolean("true only when existing code is meant to be removed."), false));

        public string Summarize(ToolArgs args) => $"write {args.GetString("path")}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var full = context.ResolvePath(args.RequireString("path"));
            var display = context.Display(full);
            if (!PathUtil.IsSafePath(full)) return ToolResult.Error("Unsafe path: links/reparse points and unverifiable paths are blocked.");
            if (Workbook.IsWorkbook(full)) return ToolResult.Error(WorkbookText.CannotWrite(display));
            if (WordText.IsDocument(full)) return ToolResult.Error(WordText.CannotWrite(display));
            if (SqliteFile.CanOpen(full) || (!File.Exists(full) && SqliteFile.HasName(full))) return ToolResult.Error(DatabaseText.CannotWrite(display));
            var content = FileWriter.Normalize(args.GetString("content") ?? throw new ToolArgException("Missing required parameter 'content'."));
            if (Directory.Exists(full)) return ToolResult.Error($"{display} is a directory.");
            if (!File.Exists(full)) return await FileWriter.CreateAsync(context, full, content, cancellationToken, _semantic);

            if (context.Tracker.CheckBeforeWrite(full, display) is { } stale) return await Unread.RefuseAsync(context, full, stale, cancellationToken, next: ToAdd(full, content));
            var original = TextFile.Read(full);
            if (original.Text.EndsWith('\n') && !content.EndsWith('\n')) content += "\n";
            string? space = null;
            if (context.Config.Agent.AutoUsing && SyntaxChecker.IsCSharp(full) && FolderNamespace.Keep(original.Text, content) is { } put) (content, space) = put;
            IReadOnlyList<string> controls;
            (content, controls) = await FileWriter.WithControlsAsync(context, full, content, _semantic, cancellationToken);
            if (ElisionGuard.CheckMarkers(context, full, original.Text, content) is { } elided) return ToolResult.Error(elided);
            if (ElisionGuard.CheckRemoval(context, args, full, original.Text, content) is { } removal) return ToolResult.Error(removal);
            if (await ElisionGuard.CheckUsesAsync(context, args, _semantic, full, original.Text, content, content, cancellationToken) is { } used) return ToolResult.Error(used);
            var result = await FileWriter.ApplyChangeAsync(context, full, original, content, "whole file", cancellationToken, _semantic);
            if ((space is not null || controls.Count > 0) && !result.IsError)
            {
                var told = new StringBuilder(result.Output.TrimEnd('\n'));
                FileWriter.AppendNamespace(told, context, space);
                FileWriter.AppendControls(told, context, controls);
                result = result with { Output = told.ToString() };
            }

            if (!result.IsError || !result.Output.Contains(FileWriter.AddsErrors) || HowToAdd(original.Text) is not { } add) return result;

            // A small model writes a long test file again as a whole to add one test, with the same mistake each time.
            return result with { Output = result.Output + "\nTo add to this file, do not write all of it again. " + add };
        }

        /// <summary>
        /// A file that the model did not know to be there. It takes its own version for written, runs the tests in it, and forgets one of them on the way back:
        /// so what the file does not have is named.
        /// </summary>
        static string? ToAdd(string full, string content)
        {
            const int MaxNames = 8;
            if (!SyntaxChecker.IsCSharp(full)) return null;
            var there = new HashSet<string>(CSharpStructure.Collect(CSharpStructure.Parse(TextFile.Read(full).Text)).Select(s => s.Name), StringComparer.Ordinal);
            var missing = CSharpStructure.Collect(CSharpStructure.Parse(content)).Where(s => s.Kind != "namespace").Select(s => s.Name).Distinct().Where(n => !there.Contains(n)).ToList();
            return missing.Count == 0 ? null
                : $"add with edit what it does not have, all of it: {string.Join(", ", missing.Take(MaxNames))}{(missing.Count > MaxNames ? $" and {missing.Count - MaxNames} more" : "")}. Leave the rest of the file as it is.";
        }

        /// <summary>The edit that puts a new member at the end of the last type of a file; null when its end is not plain.</summary>
        internal static string? HowToAdd(string text) =>
            CSharpStructure.EndOfLastType(text) is not { } last ? null
                : $"{OnlyAdd}, the end of the file:\n{last.Before}{last.End.TrimEnd('\n')}\nand this new_string:\n{last.Before}<the new member>\n{last.End.TrimEnd('\n')}";
    }

    public sealed class ReplaceSymbolTool : ITool
    {
        readonly SemanticEditCheck? _semantic;

        readonly SymbolIndex? _index;

        /// <param name="index">To say in which file a name is that this one has not; null: it is not looked for.</param>
        public ReplaceSymbolTool(SemanticEditCheck? semantic = null, SymbolIndex? index = null)
        {
            _semantic = semantic;
            _index = index;
        }

        public string Name => "replace_symbol";

        public string Description =>
            "Replace a whole C# declaration (method, property, constructor, class...) with new code. " +
            "symbol is \"Type.Member\" or \"Member\"; pass line to pick one overload. new_code is the complete declaration " +
            "including attributes. The existing /// doc comment is kept unless new_code starts with ///. " +
            "Empty new_code with delete_members true deletes the declaration.";

        public bool IsReadOnly => false;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("C# file."), true),
            ("symbol", Schema.String("Declaration to replace: \"Type.Member\", or a type."), true),
            ("new_code", Schema.String("The complete new declaration."), true),
            ("line", Schema.Integer("A line inside the declaration, to choose between overloads."), false),
            (ElisionGuard.ConfirmArgument, Schema.Boolean("true only when members of the type are meant to be removed."), false));

        public string Summarize(ToolArgs args) => $"replace_symbol {args.GetString("path")} [{args.GetString("symbol")}]";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var full = context.ResolvePath(args.RequireString("path"));
            var display = context.Display(full);
            if (!PathUtil.IsSafePath(full)) return ToolResult.Error("Unsafe path: links/reparse points and unverifiable paths are blocked.");
            if (!SyntaxChecker.IsCSharp(full)) return ToolResult.Error("replace_symbol only works on C# files; use edit.");
            if (context.Refused(full) is { } refused) return await FileWriter.StillRefusedAsync(context, full, refused, "replace_symbol cannot change a file that is not created yet.", _semantic, cancellationToken);
            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist.{ToolHelpers.SuggestSimilar(full, context)}");
            var symbol = args.RequireString("symbol");
            if (context.Tracker.CheckBeforeWrite(full, display) is { } stale) return await Unread.RefuseAsync(context, full, stale, cancellationToken, symbol);

            var newCode = FileWriter.Normalize(args.GetString("new_code") ?? args.RequireString("new_code")).Trim('\n');
            var file = TextFile.Read(full);
            var text = file.Text;
            var usings = MissingUsings.NotIn(text, newCode); // only the declaration is taken from new_code, but it needs them
            var symbols = CSharpStructure.Collect(CSharpStructure.Parse(text));
            var matches = CSharpStructure.FindSymbols(symbols, symbol);

            if (args.GetInt("line") is int line)
            {
                var containing = matches.Where(m => m.StartLine <= line && line <= m.EndLine).OrderBy(m => m.EndLine - m.StartLine).ToList();
                if (containing.Count > 0) matches = new List<CodeSymbol> { containing[0] };
            }

            if (matches.Count == 0)
            {
                var elsewhere = await DeclaredElsewhere.FindAsync(_index, context, full, symbol, symbols, cancellationToken);
                if (elsewhere.Count == 0 && SymbolCode.New(newCode, symbol, symbols) is { } add && WithMember(text, add.Type, add.Code) is { } with)
                {
                    var made = await FileWriter.ApplyChangeAsync(context, full, file, with, $"added {add.Type.QualifiedName}.{add.Name}", cancellationToken, _semantic, usings);
                    if (made.IsError) return made;
                    context.Stats.Count(AgentStats.EditMemberAdded);
                    return made with { Output = made.Output.TrimEnd('\n') + $"\n[note] {add.Type.Name} had no {add.Name}: it was added at the end of {add.Type.Name}.{(add.IsPart ? " Nothing else was taken from new_code." : "")}" };
                }

                var where = await DeclaredElsewhere.DescribeAsync(_index, context, full, symbol, elsewhere, cancellationToken);
                return ToolResult.Error($"No declaration named '{symbol}' in {display}. {(where is null ? "" : where + (elsewhere.Count > 0 ? " Read it there, and call replace_symbol with that path. " : " "))}Declared: {CSharpStructure.Brief(symbols)}");
            }

            if (matches.Count > 1)
            {
                var list = new StringBuilder($"'{symbol}' matches {matches.Count} declarations in {display}:\n");
                foreach (var m in matches) list.Append($"  line {m.StartLine}: {m.Signature}\n");
                list.Append("Pass line=<a line number above> to choose one.");
                return ToolResult.Error(list.ToString());
            }

            var target = matches[0];
            if (newCode.Trim().Length == 0)
            {
                if (!args.GetBool(ElisionGuard.ConfirmArgument))
                {
                    return ToolResult.Error($"new_code is empty: that would delete {target.QualifiedName}. Nothing was written. If it must go, repeat the call with {ElisionGuard.ConfirmArgument}=true; otherwise send its complete new code.");
                }

                return await FileWriter.ApplyChangeAsync(context, full, file, Without(text, target), $"deleted {target.Kind} {target.QualifiedName}", cancellationToken, _semantic);
            }

            var (code, note, wrong) = SymbolCode.Take(newCode, target, symbols);
            if (wrong is not null) return ToolResult.Error(wrong);
            var (more, left) = SymbolCode.ForOtherTypes(newCode, target, code, symbols);
            newCode = code;
            int spanStart = target.Node.SpanStart;
            if (newCode.TrimStart().StartsWith("///", StringComparison.Ordinal) && CSharpStructure.DocCommentStart(target.Node) is int docStart)
            {
                spanStart = docStart;
            }

            int lineStart = spanStart == 0 ? 0 : text.LastIndexOf('\n', spanStart - 1) + 1;
            bool startsLine = string.IsNullOrWhiteSpace(text.Substring(lineStart, spanStart - lineStart));
            if (!startsLine) lineStart = spanStart;
            var indent = startsLine ? text.Substring(lineStart, spanStart - lineStart) : "";

            int spanEnd = target.Node.Span.End;
            int lineEnd = text.IndexOf('\n', spanEnd);
            if (lineEnd < 0) lineEnd = text.Length;
            if (!string.IsNullOrWhiteSpace(text.Substring(spanEnd, lineEnd - spanEnd))) lineEnd = spanEnd;

            var replacement = Reindent(newCode, indent, indentFirstLine: startsLine);
            var updated = text.Substring(0, lineStart) + replacement + text.Substring(lineEnd);
            foreach (var (type, name, member) in more)
            {
                var into = CSharpStructure.Collect(CSharpStructure.Parse(updated)).FirstOrDefault(s => s.IsType && s.QualifiedName == type);
                if (into is not null && WithMember(updated, into, member) is { } with)
                {
                    updated = with;
                    newCode += "\n" + member;
                    context.Stats.Count(AgentStats.EditMemberAdded);
                    note = $"{note} Added too, because the new code uses it: {name}.".TrimStart();
                }
                else
                {
                    left.Add(name);
                }
            }

            if (left.Count > 0) note = $"{note} Not taken from new_code: {string.Join(", ", left.Distinct().Take(10))}. To change that as well, make a call of its own for it.".TrimStart();
            if (ElisionGuard.CheckMarkers(context, full, text, updated) is { } elided) return ToolResult.Error(elided);
            if (ElisionGuard.CheckRemoval(context, args, full, text, updated, target) is { } removal) return ToolResult.Error(removal);
            if (await ElisionGuard.CheckUsesAsync(context, args, _semantic, full, text, updated, target.QualifiedName + "\n" + newCode, cancellationToken) is { } used) return ToolResult.Error(used);
            var result = await FileWriter.ApplyChangeAsync(context, full, file, updated, $"replaced {target.Kind} {target.QualifiedName}", cancellationToken, _semantic, usings);
            result = await ToolHelpers.WithSettersAsync(result, _index, context, full, text, updated, cancellationToken);
            if (result.IsError && left.Count > 0) return ToolResult.Error(result.Output.TrimEnd('\n') + "\n[note] " + note);
            if (note is null || result.IsError) return result;
            context.Stats.Count(AgentStats.EditUnwrapped);
            return ToolResult.Ok(result.Output.TrimEnd('\n') + "\n[note] " + note);
        }

        /// <summary>The text with a new member at the end of a type; null when the type does not end on a line of its own.</summary>
        static string? WithMember(string text, CodeSymbol type, string code)
        {
            if (type.Node is not TypeDeclarationSyntax { CloseBraceToken: { IsMissing: false } brace } || brace.SpanStart == 0) return null;
            int line = text.LastIndexOf('\n', brace.SpanStart - 1) + 1;
            var indent = text.Substring(line, brace.SpanStart - line);
            if (line == 0 || !string.IsNullOrWhiteSpace(indent)) return null;
            var above = text.Substring(0, line).TrimEnd('\n', ' ', '\t');
            return above + (above.EndsWith("{", StringComparison.Ordinal) ? "\n" : "\n\n") + Reindent(code, indent + (indent.Contains('\t') ? "\t" : "    "), indentFirstLine: true) + "\n" + text.Substring(line);
        }

        /// <summary>The text without a declaration, its doc comment and the empty line that parted it from the others.</summary>
        static string Without(string text, CodeSymbol target)
        {
            int start = CSharpStructure.DocCommentStart(target.Node) ?? target.Node.SpanStart, end = target.Node.Span.End;
            int lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1, lineEnd = text.IndexOf('\n', end);
            if (lineEnd < 0) lineEnd = text.Length;
            if (text.Substring(lineStart, start - lineStart).Trim().Length > 0 || text.Substring(end, lineEnd - end).Trim().Length > 0) return text.Remove(start, end - start);
            var (above, below) = (text.Substring(0, lineStart), text.Substring(Math.Min(lineEnd + 1, text.Length)));
            if (above.EndsWith("\n\n", StringComparison.Ordinal)) above = above.Substring(0, above.Length - 1);
            else if (below.StartsWith("\n", StringComparison.Ordinal)) below = below.Substring(1);
            return above + below;
        }

        /// <summary>Removes the code's own common indentation and applies the declaration's indentation.</summary>
        static string Reindent(string code, string indent, bool indentFirstLine)
        {
            var lines = code.Split('\n');
            int common = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0)
                {
                    lines[i] = "";
                    continue;
                }

                var stripped = lines[i].Length >= common ? lines[i].Substring(common) : lines[i].TrimStart();
                lines[i] = (i == 0 && !indentFirstLine ? "" : indent) + stripped;
            }

            return string.Join("\n", lines);
        }
    }

    public static class StandardTools
    {
        /// <summary>The default tool set. Order is fixed so the tool list (and the prompt cache) never changes.</summary>
        /// <param name="workspace">The compiler's view of the projects, to share it with what looks at a request before the model does.</param>
        public static ToolRegistry Create(SymbolIndex? index = null, SemanticWorkspace? workspace = null)
            => Create(index, workspace, null);

        /// <summary>Optional live serial-model policy for native read batching.</summary>
        public static ToolRegistry Create(SymbolIndex? index, SemanticWorkspace? workspace, Func<bool>? preferBatchForIndependentReads)
        {
            workspace ??= new SemanticWorkspace();
            var check = new SemanticEditCheck(workspace);
            index ??= new SymbolIndex();
            var tools = new ToolRegistry()
                .Add(new ReadTool(index))
                .Add(new FileInfoTool())
                .Add(new GlobTool())
                .Add(new GrepTool())
                .Add(new OutlineTool())
                .Add(new FindSymbolTool(index))
                .Add(new FindReferencesTool(workspace, index))
                .Add(new CompareProjectsTool())
                .Add(new EditTool(check, index))
                .Add(new ReplaceSymbolTool(check, index))
                .Add(new WriteTool(check))
                .Add(new CopyFileTool())
                .Add(new RenameSymbolTool(workspace))
                .Add(new MoveSymbolTool())
                .Add(new BuildTool(check))
                .Add(new TestTool(workspace, check))
                .Add(new ChangesTool())
                .Add(new RunCommandTool())
                .Add(new SqliteQueryTool())
                .Add(new SqliteExecuteTool());
            return tools.AddProvider(new BatchReadProvider(tools, preferBatchForIndependentReads));
        }
    }
}
