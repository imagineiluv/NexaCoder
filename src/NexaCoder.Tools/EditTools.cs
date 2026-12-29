using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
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

        public EditTool(SemanticEditCheck? semantic = null) => _semantic = semantic;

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

            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist. Use write to create it.{ToolHelpers.SuggestSimilar(full, context)}");
            if (oldText == newText) return await FileWriter.UnchangedAsync(context, "old_string and new_string are identical", full, _semantic, cancellationToken, oldText);
            if (context.Tracker.CheckBeforeWrite(full, display) is { } stale) return ToolResult.Error(stale);

            var file = TextFile.Read(full);
            var match = EditMatcher.Find(file.Text, oldText, newText, args.GetBool("replace_all"), args.GetInt("near_line"));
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

                if (match.Spans.Count == 0 && ChecksSyntax(context, full) && EditMatcher.DespiteBrackets(file.Text, oldText, newText, t => SyntaxChecker.NewErrors(file.Text, t).Count == 0) is { } near)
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
            if (ChecksSyntax(context, full) &&
                SyntaxChecker.NewErrors(file.Text, updated).Count > 0 && EditMatcher.WithoutRepeatedLines(file.Text, match, t => SyntaxChecker.NewErrors(file.Text, t).Count == 0) is { } once)
            {
                updated = once;
                detail = (detail is null ? "" : detail + ", ") + "lines of new_string that stand next to old_string in the file already were not repeated";
            }

            return await FileWriter.ApplyChangeAsync(context, full, file, updated, detail, cancellationToken, _semantic);
        }

        static bool ChecksSyntax(ToolContext context, string full) =>
            SyntaxChecker.IsCSharp(full) && !string.Equals(context.Config.Agent.SyntaxCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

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

            if (context.Tracker.CheckBeforeWrite(full, display) is { } stale) return ToolResult.Error(stale);
            var original = TextFile.Read(full);
            if (original.Text.EndsWith('\n') && !content.EndsWith('\n')) content += "\n";
            if (ElisionGuard.CheckMarkers(context, full, original.Text, content) is { } elided) return ToolResult.Error(elided);
            if (ElisionGuard.CheckRemoval(context, args, full, original.Text, content) is { } removal) return ToolResult.Error(removal);
            var result = await FileWriter.ApplyChangeAsync(context, full, original, content, "whole file", cancellationToken, _semantic);
            if (!result.IsError || !result.Output.Contains(FileWriter.AddsErrors) || CSharpStructure.EndOfLastType(original.Text) is not { } last) return result;

            // A small model writes a long test file again as a whole to add one test, with the same mistake each time.
            return result with
            {
                Output = result.Output + $"\nTo add to this file, do not write all of it again. {OnlyAdd}, the end of the file:\n{last.Before}{last.End.TrimEnd('\n')}\n" +
                         $"and this new_string:\n{last.Before}<the new member>\n{last.End.TrimEnd('\n')}",
            };
        }
    }

    public sealed class ReplaceSymbolTool : ITool
    {
        readonly SemanticEditCheck? _semantic;

        public ReplaceSymbolTool(SemanticEditCheck? semantic = null) => _semantic = semantic;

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
            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist.{ToolHelpers.SuggestSimilar(full, context)}");
            if (context.Tracker.CheckBeforeWrite(full, display) is { } stale) return ToolResult.Error(stale);

            var symbol = args.RequireString("symbol");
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

            if (matches.Count == 0) return ToolResult.Error($"No declaration named '{symbol}' in {display}. Declared: {CSharpStructure.Brief(symbols)}");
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
            if (ElisionGuard.CheckMarkers(context, full, text, updated) is { } elided) return ToolResult.Error(elided);
            if (ElisionGuard.CheckRemoval(context, args, full, text, updated, target) is { } removal) return ToolResult.Error(removal);
            var result = await FileWriter.ApplyChangeAsync(context, full, file, updated, $"replaced {target.Kind} {target.QualifiedName}", cancellationToken, _semantic, usings);
            if (note is null || result.IsError) return result;
            context.Stats.Count(AgentStats.EditUnwrapped);
            return ToolResult.Ok(result.Output.TrimEnd('\n') + "\n[note] " + note);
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
        {
            workspace ??= new SemanticWorkspace();
            var check = new SemanticEditCheck(workspace);
            index ??= new SymbolIndex();
            return new ToolRegistry()
                .Add(new ReadTool(index))
                .Add(new GlobTool())
                .Add(new GrepTool())
                .Add(new OutlineTool())
                .Add(new FindSymbolTool(index))
                .Add(new FindReferencesTool(workspace, index))
                .Add(new CompareProjectsTool())
                .Add(new EditTool(check))
                .Add(new ReplaceSymbolTool(check))
                .Add(new WriteTool(check))
                .Add(new RenameSymbolTool(workspace))
                .Add(new MoveSymbolTool())
                .Add(new BuildTool())
                .Add(new TestTool(workspace))
                .Add(new ChangesTool())
                .Add(new RunCommandTool())
                .Add(new SqliteQueryTool())
                .Add(new SqliteExecuteTool());
        }
    }
}
