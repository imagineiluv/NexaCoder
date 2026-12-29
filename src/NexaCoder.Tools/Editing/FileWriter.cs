using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;
using NexaCoder.Core.Agent;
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
        /// <summary>
        /// An edit that changes nothing. A model that is sure of the wrong place sends it over and over; that the code is right
        /// already is the sign that what it looks for is elsewhere: often a few lines on, where the last test run failed.
        /// </summary>
        /// <param name="old">The text the edit was for, when it is only a part of the file.</param>
        public static async Task<ToolResult> UnchangedAsync(ToolContext context, string why, string fullPath, SemanticEditCheck? semantic, CancellationToken cancellationToken, string? old = null)
        {
            context.Stats.Count(AgentStats.EditUnchanged);
            string? incomplete = null;
            if (File.Exists(fullPath) && ChecksCompile(context, fullPath, semantic))
            {
                var evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, before: null, cancellationToken, canReadSource: path => CanReadHint(context, path));
                if (evidence.Errors is { } errors)
                {
                    return ToolResult.Error($"{why}. Nothing was changed, and {context.Display(fullPath)} does not compile as it is:\n{errors}\nThe code has to be different at these lines." +
                        (evidence.Incomplete is null ? "" : "\n" + IncompleteMessage(evidence.Incomplete)));
                }
                incomplete = evidence.Incomplete;
            }

            if (FailingLine(context, fullPath, old) is { } failing) return ToolResult.Error(why + ". Nothing was changed. " + failing +
                (incomplete is null ? "" : "\n" + IncompleteMessage(incomplete)));
            if (incomplete is not null) return ToolResult.Error(why + ". Nothing was changed. " + IncompleteMessage(incomplete));
            return ToolResult.Error(why + ". Nothing was changed. If something is still wrong, its cause is in other code: " +
                                    "look at what calls this and what reacts to it (find_references, grep), not at the same lines again.");
        }

        public const string AddsErrors = "the change would add C# syntax errors";

        static string? FailingLine(ToolContext context, string fullPath, string? old)
        {
            const int Around = 2;
            if (!File.Exists(fullPath) || context.Verification.FailsIn(fullPath, context.Root, context.Backups) is not { } fails) return null;
            var text = TextFile.Read(fullPath).Text;
            var lines = TextFile.SplitLines(text);
            if (fails.Line > lines.Count) return null;

            var ran = context.Verification.LastJob is { IsTest: true } ? "test run" : "build";
            int at = old is null ? -1 : text.IndexOf(old, StringComparison.Ordinal);
            int first = at < 0 ? 0 : TextFile.SplitLines(text.Substring(0, at) + "x").Count, last = at < 0 ? 0 : first + TextFile.SplitLines(old!.TrimEnd('\n')).Count - 1;
            var place = at < 0 ? $"The last {ran} failed at line {fails.Line} of this file"
                : fails.Line >= first && fails.Line <= last ? $"The last {ran} failed at line {fails.Line}, which is one of these lines: new_string has to be different there"
                : $"The last {ran} failed at line {fails.Line}, not at the lines of this edit ({first}-{last})";
            var shown = Enumerable.Range(fails.Line - Around, Around * 2 + 1).Where(n => n >= 1 && n <= lines.Count).Select(n => $"{n,5}| {lines[n - 1]}");
            return $"{place}. {fails.What}\n{string.Join("\n", shown)}";
        }

        /// <param name="given">Namespaces that came with the new code and that the file has no using directive for.</param>
        public static async Task<ToolResult> ApplyChangeAsync(
            ToolContext context, string fullPath, TextFileContent original, string updated, string? detail, CancellationToken cancellationToken, SemanticEditCheck? semantic = null,
            IReadOnlyList<string>? given = null)
        {
            var display = context.Display(fullPath);
            given ??= Array.Empty<string>();
            if (updated == original.Text && given.Count > 0)
            {
                // The code is there already, only its using directives were missing: they are the change.
                updated = MissingUsings.InsertAll(updated, given);
                given = Array.Empty<string>();
            }

            if (updated == original.Text) return await UnchangedAsync(context, $"The change would leave the file unchanged: {display} has exactly this code already", fullPath, semantic, cancellationToken);
            if (ElisionGuard.CheckMarkers(context, fullPath, original.Text, updated) is { } elided) return ToolResult.Error(elided);

            var syntaxMode = context.Config.Agent.SyntaxCheck.ToLowerInvariant();
            IReadOnlyList<SyntaxProblem> newErrors = Array.Empty<SyntaxProblem>();
            if (SyntaxChecker.IsCSharp(fullPath) && syntaxMode != "off")
            {
                newErrors = SyntaxChecker.NewErrors(original.Text, updated);
                if (newErrors.Count > 0 && syntaxMode == "reject")
                {
                    return Broken(context, $"{display} was not changed: {AddsErrors}", newErrors, updated);
                }
            }

            if (context.Previews is { } previews)
            {
                var text = MissingUsings.InsertAll(updated, given);
                if (newErrors.Count == 0 && AddsUsings(context, fullPath, semantic)) (text, _) = await semantic!.AddUsingsAsync(context.Root, context.Walker, fullPath, original.Text, text, cancellationToken);
                var evidence = newErrors.Count == 0 && ChecksCompile(context, fullPath, semantic)
                    ? await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, original.Text, cancellationToken, text) : null;
                bool breaks = newErrors.Count > 0 || evidence?.Errors is not null;
                previews.Add(new ChangePreview(fullPath, original.Text, text, breaks)
                {
                    VerificationIncomplete = evidence?.Incomplete is not null,
                    LocationOnlyVote = evidence?.LooseSourceOnly == true,
                });
                return ToolResult.Ok("");
            }

            // Where the model's own change is, for the snippet; directives added above it only move it down.
            var own = LineDiff.Unified(original.Text, updated, display);
            int ownLines = TextFile.SplitLines(updated).Count;
            var usings = (IReadOnlyList<string>)Array.Empty<string>();
            updated = MissingUsings.InsertAll(updated, given);
            if (newErrors.Count == 0 && AddsUsings(context, fullPath, semantic)) (updated, usings) = await semantic!.AddUsingsAsync(context.Root, context.Walker, fullPath, original.Text, updated, cancellationToken);
            if (given.Count > 0) usings = given.Concat(usings).ToList();
            if (newErrors.Count == 0 && ChecksCompile(context, fullPath, semantic) &&
                (string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "reject", StringComparison.OrdinalIgnoreCase) || StatePreflight(context, fullPath)))
            {
                var evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, original.Text, cancellationToken, updated, path => CanReadHint(context, path));
                if (evidence.Errors is { } confirmed && (string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "reject", StringComparison.OrdinalIgnoreCase) ||
                    evidence.StateAssignmentError && evidence.Incomplete is null))
                {
                    context.Stats.Count(AgentStats.EditCompileErrors);
                    return ToolResult.Error($"{display} was not changed: the edit adds confirmed compile errors:\n{confirmed}\nCorrect these exact lines using the actual declared members before retrying." +
                        (evidence.Incomplete is null ? "" : "\n" + IncompleteMessage(evidence.Incomplete)));
                }
            }
            var diff = usings.Count == 0 ? own : LineDiff.Unified(original.Text, updated, display);
            var denied = await context.AuthorizeAsync("edit", fullPath, $"Edit {display}", diff.Text, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (context.Tracker.CheckBeforeWrite(fullPath, display) is { } stale) return ToolResult.Error(stale);
            if (!MatchesOriginal(fullPath, original.SourceHash)) return ToolResult.Error($"{display} changed on disk while preparing or approving the edit. Nothing was changed.");

            bool written = TextFile.WriteIfUnchanged(fullPath, updated, original.Format, original.SourceHash, context.Backups, context.Tracker);
            context.Permissions.RecordFileWrite(display, written);
            if (!written) return ToolResult.Error($"{display} changed on disk before writing. Nothing was changed.");

            var sb = new StringBuilder($"Edited {display} (+{diff.Added} -{diff.Removed} lines");
            if (detail is not null) sb.Append("; ").Append(detail);
            sb.Append(").");
            int moved = usings.Count == 0 ? 0 : TextFile.SplitLines(updated).Count - ownLines;
            AppendUsings(sb, context, usings);
            AppendSnippet(sb, updated, own.FirstChangedNewLine + moved, own.LastChangedNewLine + moved);
            AppendSyntaxWarning(sb, newErrors);
            if (newErrors.Count == 0 && SyntaxChecker.IsCSharp(fullPath) && CSharpStructure.SameCode(original.Text, updated))
            {
                context.Stats.Count(AgentStats.EditOnlyComments);
                sb.Append("\n[note] Only comments or layout changed: the program does the same as before.");
            }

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
                    return Broken(context, $"{display} was not created: the content has C# syntax errors", errors, content);
                }
            }

            if (context.Previews is { } previews)
            {
                previews.Add(new ChangePreview(fullPath, "", content));
                return ToolResult.Ok("");
            }

            var usings = (IReadOnlyList<string>)Array.Empty<string>();
            if (errors.Count == 0 && AddsUsings(context, fullPath, semantic)) (content, usings) = await semantic!.AddUsingsAsync(context.Root, context.Walker, fullPath, null, content, cancellationToken);
            if (errors.Count == 0 && StatePreflight(context, fullPath) && ChecksCompile(context, fullPath, semantic))
            {
                var evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, before: null, cancellationToken, content, path => CanReadHint(context, path));
                if (evidence.StateAssignmentError && evidence.Incomplete is null)
                    return ToolResult.Error($"{display} was not created: confirmed inaccessible or read-only property assignment:\n{evidence.Errors}\nUse the actual existing public API. Do not change production setters.");
            }
            var lines = TextFile.SplitLines(content);
            var preview = new StringBuilder($"new file {display} ({lines.Count} lines)\n");
            foreach (var line in lines.Take(60)) preview.Append('+').Append(line).Append('\n');
            if (lines.Count > 60) preview.Append($"... ({lines.Count - 60} more lines)\n");

            var denied = await context.AuthorizeAsync("edit", fullPath, $"Create {display}", preview.ToString(), cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (!MatchesOriginal(fullPath, null) || Directory.Exists(fullPath) || context.Tracker.HasRead(fullPath))
                return ToolResult.Error($"{display} changed on disk while preparing or approving the creation. Nothing was changed.");

            bool written = TextFile.WriteIfUnchanged(fullPath, content, TextFileFormat.Utf8(TextFile.NewLineForNewFile(fullPath)), null, context.Backups, context.Tracker);
            context.Permissions.RecordFileWrite(display, written);
            if (!written) return ToolResult.Error($"{display} changed on disk before creating it. Nothing was changed.");

            var sb = new StringBuilder($"Created {display} ({lines.Count} lines).");
            await AddToProjectAsync(sb, context, fullPath, cancellationToken);
            AppendUsings(sb, context, usings);
            AppendSyntaxWarning(sb, errors);
            if (errors.Count == 0) await AppendCompileErrorsAsync(sb, context, fullPath, null, semantic, cancellationToken);
            return ToolResult.Ok(sb.ToString());
        }

        // Hash comparison also detects same-length edits and timestamps restored by an external editor.
        internal static bool MatchesOriginal(string path, string? expected) =>
            PathUtil.IsSafePath(path) && expected != BackupStore.Unreadable && BackupStore.Hash(path) == expected;

        /// <summary>The refusal, with the lines at the first error as they would have been: the model cannot read them anywhere else.</summary>
        static ToolResult Broken(ToolContext context, string what, IReadOnlyList<SyntaxProblem> errors, string text)
        {
            context.Stats.Count(AgentStats.EditBrokenSyntax);
            var lines = TextFile.SplitLines(text);
            int at = Compat.Clamp(errors[0].Line, 1, Math.Max(1, lines.Count));
            var sb = new StringBuilder(what).Append(".\n").Append(SyntaxChecker.Format(errors)).Append("\nIt would have read:\n");
            for (int i = Math.Max(1, at - 4); i <= Math.Min(lines.Count, at + 2); i++) sb.Append($"{i,5}| {lines[i - 1]}\n");
            sb.Append("Look for a brace or a line that is there twice or is missing, and send the corrected change. The file has to be valid after every single edit.");
            return ToolResult.Error(sb.ToString());
        }

        /// <summary>A classic project file lists its files: adds the new one, or says that it is missing there.</summary>
        static async Task AddToProjectAsync(StringBuilder sb, ToolContext context, string fullPath, CancellationToken cancellationToken)
        {
            if (!fullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !context.IsInsideRoot(fullPath)) return;
            var projects = ProjectItems.Missing(context.Root, fullPath);
            if (projects.Count == 0) return;

            var item = $"<Compile Include=\"{ProjectItems.Include(projects[0], fullPath)}\" />";
            var names = string.Join(", ", projects.Select(context.Display));
            if (projects.Count == 1 && context.Config.Agent.AutoAddToProject)
            {
                var file = TextFile.Read(projects[0]);
                if (ProjectItems.WithCompile(file.Text, projects[0], fullPath) is { } updated &&
                    await context.AuthorizeAsync("edit", projects[0], $"Add {Path.GetFileName(fullPath)} to {names}", LineDiff.Unified(file.Text, updated, names).Text, cancellationToken) is null && MatchesOriginal(projects[0], file.SourceHash))
                {
                    if (TextFile.WriteIfUnchanged(projects[0], updated, file.Format, file.SourceHash, context.Backups, context.Tracker))
                    {
                        context.Stats.Count(AgentStats.EditAddedToProject);
                        sb.Append($"\nNexaCoder also added it to {names}, without which it is not compiled. Do not add it there again.");
                        return;
                    }
                }
            }

            sb.Append($"\n[note] No project file has it yet, so it is not compiled and tests in it do not run. Add {item} to {(projects.Count == 1 ? names : "the one it belongs to: " + names)}.");
        }

        static bool CanReadHint(ToolContext context, string path) =>
            PathUtil.IsUnder(context.Root, path) && context.Permissions.CanProceedWithoutPrompt("read", context.Display(path));

        static bool StatePreflight(ToolContext context, string path) =>
            ModelProfile.For(context.Config) == ModelProfile.Small &&
            context.IsScopedTestSource(path);

        static bool AddsUsings(ToolContext context, string fullPath, SemanticEditCheck? semantic) => context.Config.Agent.AutoUsing && ChecksCompile(context, fullPath, semantic);

        static bool ChecksCompile(ToolContext context, string fullPath, SemanticEditCheck? semantic) =>
            semantic is not null && SyntaxChecker.IsCSharp(fullPath) && context.IsInsideRoot(fullPath) &&
            !string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

        static void AppendUsings(StringBuilder sb, ToolContext context, IReadOnlyList<string> usings)
        {
            if (usings.Count == 0) return;
            context.Stats.Count(AgentStats.EditUsingAdded, usings.Count);
            sb.Append("\nNexaCoder also added what was missing at the top: ").Append(string.Join(" ", usings.Select(u => $"using {u};")));
        }

        /// <summary>
        /// The last build failed in this file. The model often corrects the first place and leaves the next one ("and 1 more place"): those errors were there
        /// before its edit, so the edit itself does not show them.
        /// </summary>
        static bool BuildFailedIn(ToolContext context, string fullPath) =>
            context.Verification.LastReport is { Outcome: CheckOutcome.Failed } report && report.Diagnostics.Any(d => d.IsError && d.File is not null && PathUtil.Comparer.Equals(PathUtil.Normalize(d.File), fullPath));

        /// <summary>The errors a file has as it is now, or null when there are none or nothing can tell.</summary>
        internal static async Task<string?> ErrorsNowAsync(ToolContext context, string fullPath, SemanticEditCheck? semantic, CancellationToken cancellationToken) =>
            ChecksCompile(context, fullPath, semantic) ? await semantic!.RunAsync(context.Root, context.Walker, fullPath, before: null, cancellationToken) : null;

        /// <summary>Compiles the project in memory and adds the errors this change brought into the file.</summary>
        static async Task AppendCompileErrorsAsync(StringBuilder sb, ToolContext context, string fullPath, string? before, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            if (!ChecksCompile(context, fullPath, semantic)) return;
            var evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, before, cancellationToken, canReadSource: path => CanReadHint(context, path));
            if (evidence.Errors is { } errors)
            {
                context.Stats.Count(AgentStats.EditCompileErrors);
                sb.Append("\nWARNING: this change adds compile errors to the file. Repair these exact errors next, using the actual declared members (not guessed names), or make the specifically required companion edit before continuing:\n").Append(errors);
            }
            else if (BuildFailedIn(context, fullPath) && await ErrorsNowAsync(context, fullPath, semantic, cancellationToken) is { } still)
            {
                context.Stats.Count(AgentStats.EditStillErrors);
                sb.Append("\nWARNING: this file still does not compile:\n").Append(still);
            }

            if (evidence.Incomplete is { } incomplete) sb.Append("\nWARNING: ").Append(IncompleteMessage(incomplete));
        }

        static string IncompleteMessage(string reason) =>
            "Semantic check incomplete: " + reason + ". Run the real project build before treating this edit as compiling.";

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
