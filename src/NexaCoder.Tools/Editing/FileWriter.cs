using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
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
            if (context.OnlyCompares) return ToolResult.Error(why);
            SemanticEditCheck.Result? evidence = null;
            if (File.Exists(fullPath) && ChecksCompile(context, fullPath, semantic))
            {
                evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, before: null, cancellationToken, canReadSource: path => CanReadHint(context, path));
                if (evidence.Errors is { } errors)
                {
                    return ToolResult.Error($"{why}. Nothing was changed, and {context.Display(fullPath)} does not compile as it is:\n{errors}\n{Unasked.InErrors(context, fullPath, errors) ?? "The code has to be different at these lines."}" + EvidenceNotes(evidence));
                }
            }

            ToolResult WithEvidence(string message) => ToolResult.Error(message + (evidence is null ? "" : EvidenceNotes(evidence)));

            if (context.StillFound is { } ask && await ask(cancellationToken) is { } left)
            {
                context.Stats.Count(AgentStats.EditUnchangedStillFound);
                return WithEvidence($"{why}. Nothing was changed, and this still has to be put right:\n{left}\nWrite new_string as the code has to be after that.");
            }

            if (ChecksCompile(context, fullPath, semantic) && FirstChange(context, fullPath) is { Backup: null } && await semantic!.NewInterfaceAsync(context.Root, context.Walker, fullPath, cancellationToken) is { } open)
            {
                return WithEvidence($"{why}. Nothing was changed, and this is still to do: {open}");
            }

            if (FailingLine(context, fullPath, old) is { } failing) return WithEvidence(why + ". Nothing was changed. " + failing);
            if (NextStep.NewTestInstead(context, fullPath) is { } test) return WithEvidence(why + ". Nothing was changed. " + test);
            if (old is not null && SyntaxChecker.IsCSharp(fullPath) && File.Exists(fullPath) && MeantCode.SaysToAdd(context.Said) && WriteTool.HowToAdd(TextFile.Read(fullPath).Text) is { } add)
            {
                context.Stats.Count(AgentStats.EditNothingAdded);
                return WithEvidence($"{why}: you wrote that something is added, but new_string is only the code that is there already. Leave that code out of the edit. {add}");
            }

            if (NotAsSaid(context, fullPath, old) is { } said) return WithEvidence(why + ". Nothing was changed. " + said);
            if (IsMade(context, fullPath, old))
            {
                var next = evidence?.Incomplete is null && context.Verification.Verified(context.Backups) is { } passed ? $"answer the user: the last {passed} passed on this code" : $"call {(context.Verification.TestsOpen(context.Backups) ? "test" : "build")}";
                return WithEvidence($"{why}. {CodingAgent.EditIsIn}: do not send it again. Make the edits that are still missing in other places; when there are none, {next}.");
            }

            if (context.Backups.ChangedSince(context.Verification.LastVersion).FirstOrDefault(VerificationState.IsBuildInput) is { } changed)
            {
                return WithEvidence($"{why}. Nothing was changed. {CodingAgent.NotBuilt} {context.Display(changed)}, so what is left to do is a guess: " +
                                        $"call {(context.Verification.TestsOpen(context.Backups) ? "test" : "build")} now, it says what is wrong and where.");
            }
            if (evidence?.Incomplete is not null) return WithEvidence(why + ". Nothing was changed.");
            return WithEvidence(why + ". Nothing was changed. If something is still wrong, its cause is in other code: " +
                                    "look at what calls this and what reacts to it (find_references, grep), not at the same lines again.");
        }

        /// <summary>The longest member that a small model writes again without losing something on the way.</summary>
        const int MaxMemberLines = 40;

        /// <summary>The text of the model names code that it did not put into the edit. Names that the file declares are only what the text is about.</summary>
        static string? NotAsSaid(ToolContext context, string fullPath, string? old)
        {
            if (old is null || !File.Exists(fullPath)) return null;
            var text = TextFile.Read(fullPath).Text;
            var symbols = SyntaxChecker.IsCSharp(fullPath) ? CSharpStructure.Collect(CSharpStructure.Parse(text)) : new List<CodeSymbol>();
            var names = MeantCode.Missing(context.Said, old, name => symbols.Any(s => s.Name == name));
            if (names.Count == 0) return null;
            context.Stats.Count(AgentStats.EditNotAsSaid);
            var note = $"You wrote about {MeantCode.List(names)}, but new_string is the old code once more, without {(names.Count == 1 ? "it" : "them")}. new_string has to be the code as it should be after the edit.";
            int at = text.IndexOf(old, StringComparison.Ordinal);
            if (at < 0) return note;
            int first = EditMatcher.LineNumberAt(text, at + old.Length - old.TrimStart().Length), last = EditMatcher.LineNumberAt(text, at + old.TrimEnd().Length);
            var member = symbols.Where(s => !s.IsType && s.StartLine <= first && last <= s.EndLine).OrderByDescending(s => s.Depth).FirstOrDefault();
            if (member is null || member.EndLine - member.StartLine >= MaxMemberLines) return note;
            var type = member.Container.Substring(member.Container.LastIndexOf('.') + 1);
            return $"{note} {CodingAgent.WriteItWhole}: call replace_symbol with symbol \"{(type.Length > 0 ? type + "." : "")}{member.Name}\" and its complete new code.";
        }

        /// <summary>An edit of this request brought the text into the file, and no check failed since.</summary>
        static bool IsMade(ToolContext context, string fullPath, string? old)
        {
            if (context.Verification.Fails(context.Backups) is not null) return false;
            var first = context.Backups.Changes.FirstOrDefault(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, fullPath));
            if (first is null) return false;
            if (first.Backup is null || old is null || !File.Exists(first.Backup)) return true;
            return TextFile.Read(first.Backup).Text.IndexOf(old, StringComparison.Ordinal) < 0;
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
            var quotes = await QuotesAsync(context, fullPath, updated, original.Text, semantic, cancellationToken);
            if (quotes is { } written) updated = written.Text;
            var missing = (IReadOnlyList<string>)Array.Empty<string>();
            if (context.Config.Agent.AutoAddToProject && fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                (updated, missing) = ProjectItems.WithoutMissing(original.Text, updated, fullPath);
                if (missing.Count > 0) context.Stats.Count(AgentStats.EditNoSuchFile);
                if (missing.Count > 0 && SameLines(original.Text, updated)) return ToolResult.Error($"{display} was not changed: {NotThere(missing)} The rest is in it already.");
            }

            var asSent = updated;
            var spaces = await SpacesAsync(context, fullPath, updated, original.Text, semantic, cancellationToken);
            if (spaces is { } declared) updated = declared.Text;
            var twice = SyntaxChecker.IsCSharp(fullPath) ? DesignerGaps.Once(original.Text, updated) : null;
            if (twice is { } once) updated = once.Text;
            if (updated == original.Text && given.Count > 0)
            {
                // The code is there already, only its using directives were missing: they are the change.
                updated = MissingUsings.InsertAll(updated, given);
                given = Array.Empty<string>();
            }

            if (updated == original.Text) return await UnchangedAsync(context, $"The change would leave the file unchanged: {display} has exactly this code already", fullPath, semantic, cancellationToken);
            if (ElisionGuard.CheckMarkers(context, fullPath, original.Text, updated) is { } elided) return ToolResult.Error(elided);
            if (SyntaxChecker.IsCSharp(fullPath) && MissingUsings.Needless(original.Text, updated) is { Count: > 0 } needless)
            {
                context.Stats.Count(AgentStats.EditNeedlessUsing);
                bool compiles = ChecksCompile(context, fullPath, semantic) && await semantic!.CompilesAsync(context.Root, context.Walker, fullPath, cancellationToken);
                return ToolResult.Error($"{display} was not changed: it needs no \"{string.Join(" ", needless)}\", for {(needless.Count == 1 ? "that is" : "those are")} there already, or the code is in that namespace. " +
                                        (compiles ? $"{display} compiles as it is, so no using directive is missing. Go on with what is left of the request; when nothing is, call build." : "Call build to see what is missing."));
            }

            var syntaxMode = context.Config.Agent.SyntaxCheck.ToLowerInvariant();
            string? braces = null;
            IReadOnlyList<SyntaxProblem> newErrors = Array.Empty<SyntaxProblem>();
            if (syntaxMode != "off" && SyntaxChecker.Checks(fullPath, original.Text))
            {
                newErrors = SyntaxChecker.NewErrors(fullPath, original.Text, updated);
                if (newErrors.Count > 0 && SyntaxChecker.IsCSharp(fullPath) && SyntaxChecker.Errors(original.Text).Count == 0 && ClosingBraces.Repair(updated) is { } done)
                {
                    (updated, braces) = done;
                    newErrors = Array.Empty<SyntaxProblem>();
                    if (updated == original.Text) return await UnchangedAsync(context, $"Apart from the braces at its end, which are right in the file, the change would leave {display} as it is", fullPath, semantic, cancellationToken);
                }

                if (newErrors.Count > 0 && syntaxMode == "reject")
                {
                    return Broken(context, $"{display} was not changed: {(SyntaxChecker.IsCSharp(fullPath) ? AddsErrors : $"after the change it would not be valid {SyntaxChecker.Language(fullPath)}")}", newErrors, updated, SyntaxChecker.Language(fullPath));
                }
            }

            if (context.OnlyCompares) return ToolResult.Ok("");
            if (context.Previews is { } previews)
            {
                var text = MissingUsings.InsertAll(updated, given);
                if (newErrors.Count == 0 && AddsUsings(context, fullPath, semantic)) (text, _) = await semantic!.AddUsingsAsync(context.Root, context.Walker, fullPath, original.Text, text, cancellationToken);
                if (newErrors.Count == 0) (text, _) = await WithParametersAsync(context, fullPath, text, semantic, cancellationToken);
                var evidence = newErrors.Count == 0 && ChecksCompile(context, fullPath, semantic)
                    ? await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, original.Text, cancellationToken, text) : null;
                bool breaks = newErrors.Count > 0 || evidence is { Errors: not null } or { Advisory: not null };
                previews.Add(new ChangePreview(fullPath, original.Text, updated, breaks)
                {
                    VerificationIncomplete = evidence?.Incomplete is not null,
                    LocationOnlyVote = evidence?.LooseSourceOnly == true,
                });
                return ToolResult.Ok("");
            }

            // Where the model's own change is, for the snippet; directives added above it only move it down.
            var sent = spaces is null ? updated : asSent;
            var own = LineDiff.Unified(original.Text, sent, display);
            int ownLines = TextFile.SplitLines(sent).Count;
            var usings = (IReadOnlyList<string>)Array.Empty<string>();
            updated = MissingUsings.InsertAll(updated, given);
            if (newErrors.Count == 0 && AddsUsings(context, fullPath, semantic)) (updated, usings) = await semantic!.AddUsingsAsync(context.Root, context.Walker, fullPath, original.Text, updated, cancellationToken);
            if (given.Count > 0) usings = given.Concat(usings).ToList();
            int above = usings.Count == 0 && spaces is null ? 0 : TextFile.SplitLines(updated).Count - ownLines;
            var kept = (IReadOnlyList<(int Line, string Name, string Code)>)Array.Empty<(int, string, string)>();
            if (newErrors.Count == 0) (updated, kept) = await WithParametersAsync(context, fullPath, updated, semantic, cancellationToken);
            var controls = (IReadOnlyList<(int Line, string Name, string Code)>)Array.Empty<(int, string, string)>();
            if (newErrors.Count == 0 && AddsUsings(context, fullPath, semantic) && DesignerGaps.MayHave(updated))
            {
                var old = FirstChange(context, fullPath) is not { } change ? original.Text : change.Backup is { } copy && File.Exists(copy) ? TextFile.Read(copy).Text : "";
                (updated, controls) = await semantic!.MakeControlsAsync(context.Root, context.Walker, fullPath, old, updated, cancellationToken);
            }

            if (newErrors.Count == 0 && ChecksCompile(context, fullPath, semantic) &&
                (string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "reject", StringComparison.OrdinalIgnoreCase) || StatePreflight(context, fullPath)))
            {
                var evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, original.Text, cancellationToken, updated, canReadSource: path => CanReadHint(context, path));
                if (evidence.Errors is { } confirmed && (string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "reject", StringComparison.OrdinalIgnoreCase) ||
                    evidence.StateAssignmentError && evidence.Incomplete is null))
                {
                    context.Stats.Count(AgentStats.EditCompileErrors);
                    return ToolResult.Error($"{display} was not changed: the edit adds confirmed compile errors:\n{confirmed}\nCorrect these exact lines using the actual declared members before retrying." +
                        EvidenceNotes(evidence));
                }
            }
            var diff = usings.Count + kept.Count + controls.Count == 0 && spaces is null ? own : LineDiff.Unified(original.Text, updated, display);
            var permissionPreview = CompletePermissionPreview(context, original.Text, updated, diff.Text);
            if (permissionPreview is null) return ToolResult.Error("Complete edit preview exceeds caller limit; split the edit into reviewable changes.");
            var denied = await context.AuthorizeAsync("edit", fullPath, $"Edit {display}", permissionPreview, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (context.Tracker.CheckBeforeWrite(fullPath, display) is { } stale) return ToolResult.Error(stale);
            if (!MatchesOriginal(fullPath, original.SourceHash)) return ToolResult.Error($"{display} changed on disk while preparing or approving the edit. Nothing was changed.");

            bool writeSucceeded = TextFile.WriteIfUnchanged(fullPath, updated, original.Format, original.SourceHash, context.Backups, context.Tracker);
            context.Permissions.RecordFileWrite(display, writeSucceeded);
            if (!writeSucceeded) return ToolResult.Error($"{display} changed on disk before writing. Nothing was changed.");

            var sb = new StringBuilder($"Edited {display} (+{diff.Added} -{diff.Removed} lines");
            if (detail is not null) sb.Append("; ").Append(detail);
            sb.Append(").");
            if (missing.Count > 0) sb.Append("\nNexaCoder left out the items of files that do not exist: ").Append(NotThere(missing));
            AppendUsings(sb, context, usings);
            AppendBraces(sb, context, braces);
            AppendQuotes(sb, context, quotes?.What);
            AppendSpaces(sb, context, spaces?.What);
            if (twice is { } again)
            {
                context.Stats.Count(AgentStats.EditControlsTwice);
                sb.Append("\nNexaCoder left out what the file has already: ").Append(again.LeftOut);
            }

            if (controls.Count > 0)
            {
                context.Stats.Count(AgentStats.EditControlsMade);
                sb.Append($"\nNexaCoder also wrote what {string.Join(" and ", controls.Select(c => c.Name).Distinct())} still needed in InitializeComponent: ")
                    .Append(string.Join(" ", controls.Select(c => $"line {c.Line}: {c.Code}"))).Append(" Do not write it again.");
            }

            AppendParameters(sb, context, kept);
            int Now(int line) => kept.Concat(controls).Aggregate(line + above, (at, c) => c.Line <= at ? at + 1 : at);
            AppendSnippet(sb, updated, Now(own.FirstChangedNewLine), Now(own.LastChangedNewLine));
            AppendSyntaxWarning(sb, newErrors, SyntaxChecker.Language(fullPath));
            if (newErrors.Count == 0 && SyntaxChecker.IsCSharp(fullPath) && CSharpStructure.SameCode(original.Text, updated))
            {
                context.Stats.Count(AgentStats.EditOnlyComments);
                sb.Append("\n[note] Only comments or layout changed: the program does the same as before.");
            }

            if (newErrors.Count == 0) await AppendCompileErrorsAsync(sb, context, fullPath, original.Text, semantic, cancellationToken);
            await AppendSolvedAsync(sb, context, fullPath, semantic, cancellationToken);
            return ToolResult.Ok(sb.ToString());
        }

        // Full escaped text avoids diff/context truncation, hidden tails, missing newline changes,
        // and marker-looking content. No model-controlled text is parsed as a truncation marker.
        static string? CompletePermissionPreview(ToolContext context, string? before, string after, string normalPreview)
        {
            int limit = context.CompleteEditPreviewMaxChars;
            if (limit <= 0) return normalPreview;
            if ((long)(before?.Length ?? 0) + after.Length > limit) return null;
            string complete = JsonSerializer.Serialize(new { format = "complete-normalized-text-v1", before, after });
            return complete.Length <= limit ? complete : null;
        }
        public static async Task<ToolResult> CreateAsync(ToolContext context, string fullPath, string content, CancellationToken cancellationToken, SemanticEditCheck? semantic = null)
        {
            var display = context.Display(fullPath);
            var syntaxMode = context.Config.Agent.SyntaxCheck.ToLowerInvariant();
            string? braces = null;
            var quotes = await QuotesAsync(context, fullPath, content, null, semantic, cancellationToken);
            if (quotes is { } written) content = written.Text;
            var spaces = await SpacesAsync(context, fullPath, content, null, semantic, cancellationToken);
            if (spaces is { } declared) content = declared.Text;
            IReadOnlyList<SyntaxProblem> errors = Array.Empty<SyntaxProblem>();
            if (syntaxMode != "off" && SyntaxChecker.Checks(fullPath, null))
            {
                errors = SyntaxChecker.Errors(fullPath, content);
                if (errors.Count > 0 && SyntaxChecker.IsCSharp(fullPath) && ClosingBraces.Repair(content) is { } done)
                {
                    (content, braces) = done;
                    errors = Array.Empty<SyntaxProblem>();
                }

                if (errors.Count > 0 && syntaxMode == "reject")
                {
                    var language = SyntaxChecker.Language(fullPath);
                    if (context.Previews is null && !context.OnlyCompares) context.KeepRefused(fullPath, content);
                    return Broken(context, $"{display} was not created: the content {(language == "C#" ? "has C# syntax errors" : "is not valid " + language)}", errors, content, language, isKept: true);
                }
            }

            string? space = null;
            if (errors.Count == 0 && context.Config.Agent.AutoUsing && SyntaxChecker.IsCSharp(fullPath) && FolderNamespace.Add(fullPath, content) is { } put) (content, space) = put;
            if (context.OnlyCompares) return ToolResult.Ok("");
            if (context.Previews is { } previews)
            {
                previews.Add(new ChangePreview(fullPath, "", content));
                return ToolResult.Ok("");
            }

            var usings = (IReadOnlyList<string>)Array.Empty<string>();
            if (errors.Count == 0 && AddsUsings(context, fullPath, semantic)) (content, usings) = await semantic!.AddUsingsAsync(context.Root, context.Walker, fullPath, null, content, cancellationToken);
            var controls = (IReadOnlyList<string>)Array.Empty<string>();
            if (errors.Count == 0) (content, controls) = await WithControlsAsync(context, fullPath, content, semantic, cancellationToken);
            var kept = (IReadOnlyList<(int Line, string Name, string Code)>)Array.Empty<(int, string, string)>();
            if (errors.Count == 0) (content, kept) = await WithParametersAsync(context, fullPath, content, semantic, cancellationToken);
            if (errors.Count == 0 && StatePreflight(context, fullPath) && ChecksCompile(context, fullPath, semantic))
            {
                var evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, before: null, cancellationToken, content, canReadSource: path => CanReadHint(context, path));
                if (evidence.StateAssignmentError && evidence.Incomplete is null)
                    return ToolResult.Error($"{display} was not created: confirmed inaccessible or read-only property assignment:\n{evidence.Errors}\nUse the actual existing public API. Do not change production setters.");
            }
            var lines = TextFile.SplitLines(content);
            var preview = new StringBuilder($"new file {display} ({lines.Count} lines)\n");
            foreach (var line in lines.Take(60)) preview.Append('+').Append(line).Append('\n');
            if (lines.Count > 60) preview.Append($"... ({lines.Count - 60} more lines)\n");

            var permissionPreview = CompletePermissionPreview(context, null, content, preview.ToString());
            if (permissionPreview is null) return ToolResult.Error("Complete edit preview exceeds caller limit; split the edit into reviewable changes.");
            var denied = await context.AuthorizeAsync("edit", fullPath, $"Create {display}", permissionPreview, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (!MatchesOriginal(fullPath, null) || Directory.Exists(fullPath) || context.Tracker.HasRead(fullPath))
                return ToolResult.Error($"{display} changed on disk while preparing or approving the creation. Nothing was changed.");

            bool writeSucceeded = TextFile.WriteIfUnchanged(fullPath, content, TextFileFormat.Utf8(TextFile.NewLineForNewFile(fullPath)), null, context.Backups, context.Tracker);
            context.Permissions.RecordFileWrite(display, writeSucceeded);
            if (!writeSucceeded) return ToolResult.Error($"{display} changed on disk before creating it. Nothing was changed.");

            var sb = new StringBuilder($"Created {display} ({lines.Count} lines).");
            await AddToProjectAsync(sb, context, fullPath, cancellationToken);
            AppendNamespace(sb, context, space);
            AppendControls(sb, context, controls);
            AppendUsings(sb, context, usings);
            AppendParameters(sb, context, kept);
            AppendBraces(sb, context, braces);
            AppendQuotes(sb, context, quotes?.What);
            AppendSpaces(sb, context, spaces?.What);
            AppendSyntaxWarning(sb, errors, SyntaxChecker.Language(fullPath));
            if (errors.Count == 0) await AppendCompileErrorsAsync(sb, context, fullPath, null, semantic, cancellationToken);
            await AppendSolvedAsync(sb, context, fullPath, semantic, cancellationToken);
            return ToolResult.Ok(sb.ToString());
        }

        // Hash comparison also detects same-length edits and timestamps restored by an external editor.
        internal static bool MatchesOriginal(string path, string? expected) =>
            PathUtil.IsSafePath(path) && expected != BackupStore.Unreadable && BackupStore.Hash(path) == expected;

        /// <summary>The refusal, with the lines at the first error as they would have been: the model cannot read them anywhere else.</summary>
        static ToolResult Broken(ToolContext context, string what, IReadOnlyList<SyntaxProblem> errors, string text, string language, bool isKept = false)
        {
            context.Stats.Count(AgentStats.EditBrokenSyntax);
            var lines = TextFile.SplitLines(text);
            int at = Compat.Clamp(errors[0].Line, 1, Math.Max(1, lines.Count));
            var sb = new StringBuilder(what).Append(".\n").Append(SyntaxChecker.Format(errors)).Append("\nIt would have read:\n");
            for (int i = Math.Max(1, at - 4); i <= Math.Min(lines.Count, at + 2); i++) sb.Append($"{i,5}| {lines[i - 1]}\n");
            if (language == "C#" && ClosingBraces.Where(text) is { } where) sb.Append(where).Append('\n');
            sb.Append(language switch
                {
                    "C#" => "Look for a brace or a line that is there twice or is missing",
                    "XML" => "Look for a tag that is not closed or closed twice, an attribute that is there twice, a quote that is missing, or a < or & that has to be &lt; or &amp;",
                    _ => "Look for lines of the file that new_string has once more, a comma or a bracket that is missing or there twice, or a quote or \\ in a text that needs a \\ before it",
                })
                .Append(isKept ? $". The text is kept: {CorrectRefused}" : ", and send the corrected change. The file has to be valid after every single edit.");
            return ToolResult.Error(sb.ToString());
        }

        internal const string CorrectRefused = "correct only the wrong lines with edit, and the file is created as soon as it has no syntax errors.";

        /// <summary>An edit of a new file that was refused: it changes the text that was kept, and creates the file when that is right now.</summary>
        internal static async Task<ToolResult> CorrectRefusedAsync(ToolContext context, string fullPath, string kept, string oldText, string newText, ToolArgs args, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            var display = context.Display(fullPath);
            if (oldText == newText) return await StillRefusedAsync(context, fullPath, kept, "old_string and new_string are identical, so nothing was corrected.", semantic, cancellationToken);
            var match = EditMatcher.Find(kept, oldText, newText, args.GetBool("replace_all"), args.GetInt("near_line"));
            if (match.Error is not null && match.Spans.Count == 0 && QuoteRuns.Meant(oldText) is { } meant &&
                EditMatcher.Find(kept, meant, QuoteRuns.Meant(newText) ?? newText, args.GetBool("replace_all"), args.GetInt("near_line")) is { Error: null } inText) match = inText;
            if (match.Error is not null) return ToolResult.Error($"{display} is not created yet. In the text that was kept for it: {match.Error}");
            var result = await CreateAsync(context, fullPath, EditMatcher.Apply(kept, match), cancellationToken, semantic);
            if (!result.IsError && context.Previews is null) context.Stats.Count(AgentStats.EditRefusedFile);
            return result;
        }

        /// <summary>A call that cannot correct a new file that was refused: why, and once more what is wrong with the text.</summary>
        internal static async Task<ToolResult> StillRefusedAsync(ToolContext context, string fullPath, string kept, string why, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            const string Error = "ERROR: ";
            var again = await CreateAsync(context, fullPath, kept, cancellationToken, semantic);
            return again.IsError && again.Output.StartsWith(Error, StringComparison.Ordinal) ? again with { Output = Error + why + " " + again.Output.Substring(Error.Length) } : again;
        }

        /// <summary>The text that was kept for a file that is not created yet, with line numbers as read shows them.</summary>
        internal static string ShowRefused(string display, string kept, int? offset, int? limit, int maxChars)
        {
            var lines = TextFile.SplitLines(kept);
            int first = Compat.Clamp(offset ?? 1, 1, Math.Max(1, lines.Count));
            var sb = new StringBuilder($"{display} is not created yet: its text has syntax errors. This text was kept for it; {CorrectRefused}\n");
            for (int i = first; i <= lines.Count && i < first + Math.Max(1, limit ?? lines.Count) && sb.Length < maxChars; i++) sb.Append($"{i,5}| {lines[i - 1]}\n");
            return sb.ToString().TrimEnd('\n');
        }

        /// <summary>A classic project file lists its files: adds the new one, or says that it is missing there.</summary>
        static async Task AddToProjectAsync(StringBuilder sb, ToolContext context, string fullPath, CancellationToken cancellationToken)
        {
            if (!context.IsInsideRoot(fullPath)) return;
            var projects = ProjectItems.Missing(context.Root, fullPath);
            if (projects.Count == 0) return;

            var item = ProjectItems.Item(projects[0], fullPath);
            var names = string.Join(", ", projects.Select(context.Display));
            if (projects.Count == 1 && context.Config.Agent.AutoAddToProject)
            {
                var file = TextFile.Read(projects[0]);
                if (ProjectItems.WithItem(file.Text, projects[0], fullPath) is { } updated &&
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

            var missing = SyntaxChecker.IsCSharp(fullPath) ? "it is not compiled and tests in it do not run" : "it is not part of the program";
            sb.Append($"\n[note] No project file has it yet, so {missing}. Add {item} to {(projects.Count == 1 ? names : "the one it belongs to: " + names)}.");
        }

        static bool CanReadHint(ToolContext context, string path) =>
            PathUtil.IsUnder(context.Root, path) && context.Permissions.CanProceedWithoutPrompt("read", context.Display(path));

        static bool StatePreflight(ToolContext context, string path) =>
            ModelProfile.For(context.Config) == ModelProfile.Small &&
            context.IsScopedTestSource(path);

        static bool AddsUsings(ToolContext context, string fullPath, SemanticEditCheck? semantic) => context.Config.Agent.AutoUsing && ChecksCompile(context, fullPath, semantic);

        static bool ChecksCompile(ToolContext context, string fullPath, SemanticEditCheck? semantic) =>
            semantic is not null && SyntaxChecker.IsCSharp(fullPath) && context.IsInsideRoot(fullPath) && !IsOff(context);

        static bool IsOff(ToolContext context) => string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

        static void AppendUsings(StringBuilder sb, ToolContext context, IReadOnlyList<string> usings)
        {
            if (usings.Count == 0) return;
            context.Stats.Count(AgentStats.EditUsingAdded, usings.Count);
            sb.Append("\nNexaCoder also added what was missing at the top: ").Append(string.Join(" ", usings.Select(u => $"using {u};")));
        }

        /// <summary>The text of a class with fields for the parameters of its constructor that other methods use. For a small model: a large one writes them itself, with the names it wants.</summary>
        static async Task<(string Text, IReadOnlyList<(int Line, string Name, string Code)> Added)> WithParametersAsync(ToolContext context, string fullPath, string content, SemanticEditCheck? semantic, CancellationToken cancellationToken) =>
            AddsUsings(context, fullPath, semantic) && ModelProfile.For(context.Config) == ModelProfile.Small
                ? await semantic!.KeepParametersAsync(context.Root, context.Walker, fullPath, content, cancellationToken) : (content, Array.Empty<(int, string, string)>());

        static void AppendParameters(StringBuilder sb, ToolContext context, IReadOnlyList<(int Line, string Name, string Code)> kept)
        {
            if (kept.Count == 0) return;
            context.Stats.Count(AgentStats.EditParametersKept);
            sb.Append($"\nNexaCoder also kept {string.Join(" and ", kept.Select(k => k.Name).Where(n => n.Length > 0).Distinct())} of the constructor in a field, for the methods that use it: ")
                .Append(string.Join(" ", kept.Where(k => k.Name.Length > 0).Select(k => $"line {k.Line}: {k.Code}"))).Append(" Do not write it again.");
        }

        /// <summary>The text of a window with the fields of its controls.</summary>
        internal static async Task<(string Text, IReadOnlyList<string> Names)> WithControlsAsync(ToolContext context, string fullPath, string content, SemanticEditCheck? semantic, CancellationToken cancellationToken) =>
            AddsUsings(context, fullPath, semantic) && DesignerGaps.MayHave(content)
                ? await semantic!.DeclareControlsAsync(context.Root, context.Walker, fullPath, content, cancellationToken) : (content, Array.Empty<string>());

        internal static void AppendControls(StringBuilder sb, ToolContext context, IReadOnlyList<string> names)
        {
            if (names.Count == 0) return;
            context.Stats.Count(AgentStats.EditControlsDeclared);
            sb.Append($"\nNexaCoder also declared the fields that were missing at the end of the class: {string.Join(", ", names)}. Do not declare them again.");
        }

        internal static void AppendNamespace(StringBuilder sb, ToolContext context, string? name)
        {
            if (name is null) return;
            context.Stats.Count(AgentStats.EditNamespace);
            sb.Append($"\nNexaCoder also put the code into namespace {name}, which it was written without. Leave it there.");
        }

        static void AppendBraces(StringBuilder sb, ToolContext context, string? braces)
        {
            if (braces is null) return;
            context.Stats.Count(AgentStats.EditBraces);
            sb.Append("\nNexaCoder also put the end of the file right: ").Append(braces).Append('.');
        }

        /// <summary>New C# text with """ where "\"" was meant, put right (see QuoteRuns); null when there is nothing to do.</summary>
        static async Task<(string Text, string What)?> QuotesAsync(ToolContext context, string fullPath, string text, string? before, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            if (!SyntaxChecker.IsCSharp(fullPath) || string.Equals(context.Config.Agent.SyntaxCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase) || text.IndexOf("\"\"\"", StringComparison.Ordinal) < 0) return null;
            var version = semantic is null || IsOff(context) || !context.IsInsideRoot(fullPath) ? null : await semantic.LanguageVersionAsync(context.Root, context.Walker, fullPath, cancellationToken);
            return QuoteRuns.Repair(text, before, version);
        }

        static void AppendQuotes(StringBuilder sb, ToolContext context, string? quotes)
        {
            if (quotes is null) return;
            context.Stats.Count(AgentStats.EditQuotes);
            sb.Append("\nNexaCoder also put the quotes right: ").Append(quotes).Append('.');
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

        /// <summary>New text of a XAML file with its xmlns declarations put right (see XamlSpaces); null when there is nothing to do.</summary>
        static async Task<(string Text, string What)?> SpacesAsync(ToolContext context, string fullPath, string text, string? before, SemanticEditCheck? semantic, CancellationToken cancellationToken) =>
            !context.Config.Agent.AutoUsing || semantic is null || IsOff(context) || !XamlNames.IsXaml(fullPath) || !context.IsInsideRoot(fullPath) || !XamlSpaces.MayNeed(text) ? null
                : await semantic.XamlSpacesAsync(context.Root, context.Walker, fullPath, before, text, cancellationToken);

        static string NotThere(IReadOnlyList<string> files) =>
            $"{string.Join(", ", files.Take(6))}{(files.Count > 6 ? ", ..." : "")} {(files.Count == 1 ? "is" : "are")} not in the folder of the project. If you need such a file, create it with write: it is added to the project then.";

        /// <summary>Whether two texts differ at most in the space around their lines.</summary>
        static bool SameLines(string a, string b) => TextFile.SplitLines(a).Select(l => l.Trim()).Where(l => l.Length > 0).SequenceEqual(TextFile.SplitLines(b).Select(l => l.Trim()).Where(l => l.Length > 0));

        static void AppendSpaces(StringBuilder sb, ToolContext context, string? spaces)
        {
            if (spaces is null) return;
            context.Stats.Count(AgentStats.EditXamlSpaces);
            sb.Append("\nNexaCoder also put the namespaces of the XAML right: ").Append(spaces).Append('.');
        }

        /// <summary>Compiles the project in memory and adds the errors this change brought into the file.</summary>
        static async Task AppendCompileErrorsAsync(StringBuilder sb, ToolContext context, string fullPath, string? before, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            if (XamlNames.IsXaml(fullPath) && semantic is not null && context.IsInsideRoot(fullPath) && !IsOff(context))
            {
                var now = TextFile.Read(fullPath).Text;
                var empty = XamlEmpty.Find(now, before);
                var tooMany = XamlChildren.Find(now, before);
                if (empty is not null) context.Stats.Count(AgentStats.EditXamlEmpty);
                if (tooMany is not null) context.Stats.Count(AgentStats.EditXamlChildren);
                if (empty is not null || tooMany is not null)
                {
                    sb.Append("\nWARNING: the project does not build with this:\n").Append(string.Join("\n", new[] { empty, tooMany }.Where(t => t is not null)));
                }

                if (await semantic.XamlNamesAsync(context.Root, context.Walker, fullPath, before, cancellationToken) is not { } names) return;
                context.Stats.Count(AgentStats.EditXamlNames);
                sb.Append("\nWARNING: the build does not check this, but it does not work when the program runs:\n").Append(names);
                return;
            }

            if (!ChecksCompile(context, fullPath, semantic)) return;
            bool IsNew(string file) => FirstChange(context, file) is { Backup: null };
            var evidence = await semantic!.AnalyzeAsync(context.Root, context.Walker, fullPath, before, cancellationToken, isNew: IsNew, canReadSource: path => CanReadHint(context, path));
            var errors = evidence.Errors;
            sb.Append(EvidenceNotes(evidence));
            if (errors is null && (context.DoNotCompile.Contains(fullPath) || BuildFailedIn(context, fullPath)) &&
                await semantic.RunAsync(context.Root, context.Walker, fullPath, null, cancellationToken, isNew: IsNew) is { } still)
            {
                context.Stats.Count(AgentStats.EditStillErrors);
                sb.Append("\nWARNING: this file still does not compile:\n").Append(still);
                if (Unasked.InErrors(context, fullPath, still) is { } extra) sb.Append('\n').Append(extra);
                return;
            }

            if (errors is null)
            {
                if (evidence.Incomplete is null) context.DoNotCompile.Remove(fullPath);
                var text = TextFile.Read(fullPath).Text;
                if (TextAsNumber.Found(before, text) is { } number)
                {
                    context.Stats.Count(AgentStats.EditTextAsNumber);
                    sb.Append("\nWARNING: ").Append(number);
                }

                if (await semantic.CastBackAsync(context.Root, context.Walker, fullPath, before ?? "", cancellationToken) is { } cast)
                {
                    context.Stats.Count(AgentStats.EditCastBack);
                    sb.Append("\nWARNING: ").Append(cast);
                }

                if (await semantic.RaisedNameAsync(context.Root, context.Walker, fullPath, before ?? "", cancellationToken) is { } raised)
                {
                    context.Stats.Count(AgentStats.EditRaisedName);
                    sb.Append("\nWARNING: ").Append(raised);
                }

                if (await semantic.UnboundRowAsync(context.Root, context.Walker, fullPath, before ?? "", cancellationToken) is { } unbound)
                {
                    context.Stats.Count(AgentStats.EditUnboundRow);
                    sb.Append("\nWARNING: ").Append(unbound);
                }

                if (await semantic.UnaskedDigitsAsync(context.Root, context.Walker, context.Request, fullPath, before ?? "", cancellationToken) is { } digits)
                {
                    context.Stats.Count(AgentStats.EditDigits);
                    sb.Append("\nWARNING: ").Append(digits);
                }

                if (await semantic.EmptyBodyAsync(context.Root, context.Walker, fullPath, before ?? "", cancellationToken) is { } nothing)
                {
                    context.Stats.Count(AgentStats.EditEmptyBody);
                    sb.Append("\nWARNING: ").Append(nothing);
                }

                if (await semantic.ObjectAsTextAsync(context.Root, context.Walker, fullPath, before ?? "", cancellationToken) is { } objects)
                {
                    context.Stats.Count(AgentStats.EditObjectAsText);
                    sb.Append("\nWARNING: ").Append(objects);
                }

                if (IsNew(fullPath) && await semantic.NewInterfaceAsync(context.Root, context.Walker, fullPath, cancellationToken) is { } other)
                {
                    context.Stats.Count(AgentStats.EditNewInterface);
                    sb.Append("\nWARNING: ").Append(other);
                    return;
                }

                string? Original(string path) => FirstChange(context, path) is not { } change ? null : change.Backup is { } copy && File.Exists(copy) ? TextFile.Read(copy).Text : "";
                if (DesignerGaps.MayHave(text) && await semantic.DesignerGapsAsync(context.Root, context.Walker, fullPath, Original, cancellationToken) is { } gaps)
                {
                    context.Stats.Count(AgentStats.EditDesigner);
                    sb.Append("\nWARNING: ").Append(gaps);
                    return;
                }

                var first = FirstChange(context, fullPath);
                var original = first is { Backup: { } backup } && File.Exists(backup) ? TextFile.Read(backup).Text : first is null ? before ?? "" : "";
                if (!CultureLeft.IsAdded(original, text) || await semantic.CultureLeftAsync(context.Root, context.Walker, fullPath, original, cancellationToken) is not { } left) return;
                context.Stats.Count(AgentStats.EditCultureLeft);
                sb.Append("\nWARNING: ").Append(left);
                return;
            }

            context.DoNotCompile.Add(fullPath);
            context.Stats.Count(AgentStats.EditCompileErrors);
            sb.Append("\nWARNING: this change adds compile errors to the file. Repair these exact errors next, using the actual declared members (not guessed names), or make the specifically required companion edit before continuing:\n").Append(errors);
            if (Unasked.InErrors(context, fullPath, errors) is { } unasked) sb.Append('\n').Append(unasked);
        }

        static string IncompleteMessage(string reason) =>
            "Semantic check incomplete: " + reason + ". Run the real project build before treating this edit as compiling.";

        static string EvidenceNotes(SemanticEditCheck.Result evidence) =>
            (evidence.Advisory is null ? "" : "\nWARNING: Partial semantic diagnostics (project references unresolved; not used to reject the edit):\n" + evidence.Advisory) +
            (evidence.Incomplete is null ? "" : "\nWARNING: " + IncompleteMessage(evidence.Incomplete));

        /// <summary>
        /// Files that did not compile after an earlier edit, and do now. An 8B model that had used a class before it wrote it was not told, and added using directives for it
        /// until its steps were used up.
        /// </summary>
        static async Task AppendSolvedAsync(StringBuilder sb, ToolContext context, string fullPath, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            const int MaxFiles = 3;
            if (!ChecksCompile(context, fullPath, semantic)) return;
            foreach (var file in context.DoNotCompile.Where(f => !PathUtil.Comparer.Equals(f, fullPath)).Take(MaxFiles).ToList())
            {
                if (File.Exists(file) && !await semantic!.CompilesAsync(context.Root, context.Walker, file, cancellationToken)) continue;
                context.DoNotCompile.Remove(file);
                if (File.Exists(file)) sb.Append($"\n[note] {context.Display(file)} compiles now: the errors reported there are gone, and it needs no using directive.");
            }
        }

        /// <summary>What this request did to a file first: without a backup it created the file.</summary>
        static FileChange? FirstChange(ToolContext context, string fullPath) =>
            context.Backups.Changes.FirstOrDefault(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, fullPath));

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

        static void AppendSyntaxWarning(StringBuilder sb, IReadOnlyList<SyntaxProblem> errors, string language)
        {
            if (errors.Count == 0) return;
            sb.Append("\nWARNING: the file now has " + language + " syntax errors. Fix them next:\n").Append(SyntaxChecker.Format(errors));
        }

        public static string Normalize(string text) => text.Replace("\r\n", "\n");
    }
}
