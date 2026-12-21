using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// The common write path for edit, write and replace_symbol: syntax check, diff preview and approval,
    /// backup, write in the original encoding and line endings, then a short report for the model.
    /// </summary>
    internal static class FileWriter
    {
        public static async Task<ToolResult> ApplyChangeAsync(
            ToolContext context, string fullPath, TextFileContent original, string updated, string? detail, CancellationToken cancellationToken, SemanticEditCheck? semantic = null)
        {
            var display = context.Display(fullPath);
            if (updated == original.Text) return ToolResult.Error("The change would leave the file unchanged.");
            if (ElisionGuard.CheckMarkers(context, fullPath, original.Text, updated) is { } elided) return ToolResult.Error(elided);

            var syntaxMode = context.Config.Agent.SyntaxCheck.ToLowerInvariant();
            IReadOnlyList<SyntaxProblem> newErrors = Array.Empty<SyntaxProblem>();
            if (SyntaxChecker.IsCSharp(fullPath) && syntaxMode != "off")
            {
                newErrors = SyntaxChecker.NewErrors(original.Text, updated);
                if (newErrors.Count > 0 && syntaxMode == "reject")
                {
                    return ToolResult.Error($"Change rejected because it would add C# syntax errors (the file was not modified):\n{SyntaxChecker.Format(newErrors)}");
                }
            }

            var diff = LineDiff.Unified(original.Text, updated, display);
            var denied = await context.AuthorizeAsync("edit", fullPath, $"Edit {display}", diff.Text, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            context.Backups.Save(fullPath);
            TextFile.Write(fullPath, updated, original.Format);
            context.Backups.Written(fullPath);
            context.Tracker.Record(fullPath);

            var sb = new StringBuilder($"Edited {display} (+{diff.Added} -{diff.Removed} lines");
            if (detail is not null) sb.Append("; ").Append(detail);
            sb.Append(").");
            AppendSnippet(sb, updated, diff.FirstChangedNewLine, diff.LastChangedNewLine);
            AppendSyntaxWarning(sb, newErrors);
            if (newErrors.Count == 0) await AppendCompileErrorsAsync(sb, context, fullPath, original.Text, semantic, cancellationToken);
            return ToolResult.Ok(sb.ToString());
        }

        public static async Task<ToolResult> CreateAsync(ToolContext context, string fullPath, string content, CancellationToken cancellationToken, SemanticEditCheck? semantic = null)
        {
            var display = context.Display(fullPath);
            var syntaxMode = context.Config.Agent.SyntaxCheck.ToLowerInvariant();
            IReadOnlyList<SyntaxProblem> errors = Array.Empty<SyntaxProblem>();
            if (SyntaxChecker.IsCSharp(fullPath) && syntaxMode != "off")
            {
                errors = SyntaxChecker.Errors(content);
                if (errors.Count > 0 && syntaxMode == "reject")
                {
                    return ToolResult.Error($"File not created because it has C# syntax errors:\n{SyntaxChecker.Format(errors)}");
                }
            }

            var lines = TextFile.SplitLines(content);
            var preview = new StringBuilder($"new file {display} ({lines.Count} lines)\n");
            foreach (var line in lines.Take(60)) preview.Append('+').Append(line).Append('\n');
            if (lines.Count > 60) preview.Append($"... ({lines.Count - 60} more lines)\n");

            var denied = await context.AuthorizeAsync("edit", fullPath, $"Create {display}", preview.ToString(), cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            context.Backups.Save(fullPath);
            TextFile.Write(fullPath, content, TextFileFormat.Utf8(TextFile.NewLineForNewFile(fullPath)));
            context.Backups.Written(fullPath);
            context.Tracker.Record(fullPath);

            var sb = new StringBuilder($"Created {display} ({lines.Count} lines).");
            AppendSyntaxWarning(sb, errors);
            if (errors.Count == 0) await AppendCompileErrorsAsync(sb, context, fullPath, null, semantic, cancellationToken);
            return ToolResult.Ok(sb.ToString());
        }

        /// <summary>Compiles the project in memory and adds the errors this change brought into the file.</summary>
        static async Task AppendCompileErrorsAsync(StringBuilder sb, ToolContext context, string fullPath, string? before, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            if (semantic is null || !SyntaxChecker.IsCSharp(fullPath) || !context.IsInsideRoot(fullPath)) return;
            if (string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase)) return;
            var errors = await semantic.RunAsync(context.Root, context.Walker, fullPath, before, cancellationToken);
            if (errors is null) return;
            context.Stats.Count(AgentStats.EditCompileErrors);
            sb.Append("\nWARNING: this change adds compile errors to the file. Fix them next, unless another edit you still have to make resolves them:\n").Append(errors);
        }

        /// <summary>A longer change shows only its first and last lines: that is where a wrong place or a lost brace shows.</summary>
        const int MaxSnippetLines = 15;
        const int SnippetEnds = 6;

        /// <summary>Shows the changed lines so the model can verify the result without another read.</summary>
        static void AppendSnippet(StringBuilder sb, string text, int firstLine, int lastLine)
        {
            var lines = TextFile.SplitLines(text);
            if (lines.Count == 0) return;
            int from = Compat.Clamp(firstLine - 1, 1, lines.Count);
            int to = Compat.Clamp(lastLine + 1, from, lines.Count);
            sb.Append($"\nLines {from}-{to} now:\n");
            bool cut = to - from + 1 > MaxSnippetLines;
            for (int i = from; i <= to; i++)
            {
                if (cut && i == from + SnippetEnds)
                {
                    sb.Append("     ...\n");
                    i = to - SnippetEnds + 1;
                }

                sb.Append($"{i,5}| {lines[i - 1]}\n");
            }
        }

        static void AppendSyntaxWarning(StringBuilder sb, IReadOnlyList<SyntaxProblem> errors)
        {
            if (errors.Count == 0) return;
            sb.Append("\nWARNING: the file now has C# syntax errors. Fix them next:\n").Append(SyntaxChecker.Format(errors));
        }

        public static string Normalize(string text) => text.Replace("\r\n", "\n");
    }
}
