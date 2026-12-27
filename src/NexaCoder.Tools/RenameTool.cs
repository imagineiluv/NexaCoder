using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools
{
    /// <summary>Renames a C# symbol in the whole repository with one call (see <see cref="Renamer"/>).</summary>
    public sealed class RenameSymbolTool : ITool
    {
        const int MaxMentions = 10;
        const int PreviewLinesPerFile = 40;

        /// <summary>Files that can name a C# symbol where the C# compiler does not look.</summary>
        static readonly HashSet<string> OtherExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".xaml", ".cshtml", ".razor", ".aspx", ".ascx", ".config", ".settings", ".resx", ".md" };

        readonly SemanticWorkspace _workspace;

        public RenameSymbolTool(SemanticWorkspace workspace) => _workspace = workspace;

        public string Name => "rename_symbol";

        public string Description =>
            "Rename a C# type, method, property, field, parameter or local everywhere it is used, in all projects, resolved by the compiler " +
            "(overrides, interface implementations, constructors, nameof). Changes nothing if the result would not compile. " +
            "Give name (\"Type.Member\"), or path and line of its declaration, and new_name without the type.";

        public bool IsReadOnly => false;

        public JsonObject Parameters { get; } = Schema.Object(
            ("new_name", Schema.String("The new name alone, without its type."), true),
            ("name", Schema.String("The symbol now, qualified with its type if other symbols have the name."), false),
            ("path", Schema.String("File where the symbol is declared or used; with line it picks one symbol, e.g. one overload or a local."), false),
            ("line", Schema.Integer("Line in path (1-based)."), false));

        public string Summarize(ToolArgs args) => $"rename_symbol {args.GetString("name") ?? $"{args.GetString("path")}:{args.GetInt("line")}"} to {args.GetString("new_name")}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var newName = args.RequireString("new_name").Trim();
            var name = args.GetString("name")?.Trim();
            var line = args.GetInt("line");
            var path = args.GetString("path");
            if (newName.IndexOf('.') >= 0) newName = newName.Substring(newName.LastIndexOf('.') + 1);
            string? file = null;
            if (!string.IsNullOrEmpty(path) && line is not null)
            {
                file = context.ResolvePath(path);
                if (!File.Exists(file)) return ToolResult.Error($"{context.Display(file)} does not exist.");
            }
            else if (string.IsNullOrEmpty(name))
            {
                return ToolResult.Error("Give name, or path and line.");
            }

            _workspace.MaxFileBytes = context.Limits.MaxFileBytes;
            var (plan, problem) = await _workspace.UseAsync(context.Root, context.Walker, snapshot =>
            {
                var (targets, text, _) = FindReferencesTool.Resolve(snapshot, context, name, file, line, null);
                return targets is null ? (null, text) : (Renamer.Plan(snapshot, targets, newName), "");
            }, cancellationToken);
            if (plan is null) return ToolResult.Error(problem);
            if (plan.Problem is not null) return ToolResult.Error($"Cannot rename {plan.Symbol} to {newName}, nothing was changed: {plan.Problem.Replace(PathUtil.Normalize(context.Root) + Path.DirectorySeparatorChar, "")}.");
            if (plan.Files.FirstOrDefault(f => !context.IsInsideRoot(f.File)).File is { } outside) return ToolResult.Error($"{outside} is outside the repository and uses the name; nothing was changed.");

            var originals = new Dictionary<string, TextFileContent>(PathUtil.Comparer);
            foreach (var f in plan.Files)
            {
                var now = TextFile.Read(f.File);
                if (now.Text != f.Before) return ToolResult.Error($"{context.Display(f.File)} changed meanwhile; nothing was changed. Call rename_symbol again.");
                originals[f.File] = now;
            }

            if (await AuthorizeAsync(plan, newName, context, cancellationToken) is { } denied) return ToolResult.Error(denied);

            if (plan.Files.Any(f => !FileWriterSafe(f.File, originals[f.File].SourceHash)))
                return ToolResult.Error("Files changed while awaiting approval; nothing was changed. Call rename_symbol again.");

            var applied = new List<string>();
            foreach (var f in plan.Files)
            {
                // Preserve the model's read state; verify each file, including changes between the approval and its turn.
                bool known = context.Tracker.HasRead(f.File) && context.Tracker.CheckBeforeWrite(f.File, "") is null;
                if (!TextFile.WriteIfUnchanged(f.File, f.After, originals[f.File].Format, originals[f.File].SourceHash, context.Backups, context.Tracker))
                    return ToolResult.Error($"{context.Display(f.File)} changed during rename; {applied.Count} file(s) already written. Review or /undo.");
                applied.Add(f.File);
                if (!known) context.Tracker.Forget(f.File);
            }

            var sb = new StringBuilder($"Renamed {plan.Symbol} to {newName}: {plan.Files.Sum(f => f.Places)} place(s) in {plan.Files.Count} file(s).\n");
            foreach (var f in plan.Files) sb.Append($"  {context.Display(f.File)} ({f.Places})\n");
            sb.Append(plan.Incomplete.Count == 0
                ? "The changed projects compile in memory without new errors.\n"
                : $"Some references could not be resolved, so call build to be sure: {string.Join("; ", plan.Incomplete.Take(3))}.\n");
            if (plan.Unresolved > 0) sb.Append($"{plan.Unresolved} other use(s) of the old name do not resolve to any symbol and were left.\n");
            AppendMentions(sb, plan, context, cancellationToken);
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        static bool FileWriterSafe(string path, string? hash) => PathUtil.IsSafePath(path) && hash is not null && BackupStore.Hash(path) == hash;

        /// <summary>One question for all files: half a rename is worse than none. A file that a rule protects stops all of it.</summary>
        static async Task<string?> AuthorizeAsync(RenamePlan plan, string newName, ToolContext context, CancellationToken cancellationToken)
        {
            var effects = plan.Files.Select(f => (Path: context.Display(f.File), Effect: context.Permissions.Evaluate("edit", context.Display(f.File)))).ToList();
            var resource = effects.FirstOrDefault(e => e.Effect == PermissionEffect.Deny).Path ?? effects.FirstOrDefault(e => e.Effect == PermissionEffect.Ask).Path;
            if (resource is null) return null;
            var preview = new StringBuilder();
            foreach (var f in plan.Files) preview.Append(LineDiff.Unified(f.Before, f.After, context.Display(f.File), context: 0, maxLines: PreviewLinesPerFile).Text.TrimEnd()).Append('\n');
            var result = await context.Permissions.RequestAsync(
                new PermissionRequest("edit", resource, $"Rename {plan.Symbol} to {newName} in {plan.Files.Count} file(s)", preview.ToString()), cancellationToken);
            if (!result.Allowed) return result.Reason;
            foreach (var f in plan.Files.Where(f => !context.Display(f.File).Equals(resource, PathUtil.Comparison)
                && context.Permissions.RequiresExplicitApproval("edit", context.Display(f.File))))
            {
                var denied = await context.AuthorizeAsync("edit", f.File, $"Rename in {context.Display(f.File)}", null, cancellationToken);
                if (denied is not null) return denied;
            }
            return null;
        }

        /// <summary>Where the old name still stands: comments, strings, XAML, or another symbol with the same name.</summary>
        static void AppendMentions(StringBuilder sb, RenamePlan plan, ToolContext context, CancellationToken cancellationToken)
        {
            var old = plan.OldName;
            var word = new Regex(@"\b" + Regex.Escape(old) + @"\b", RegexOptions.CultureInvariant);
            var found = new List<string>();
            foreach (var file in context.Walker.EnumerateFiles(context.Root).Where(f => OtherExtensions.Contains(Path.GetExtension(f))))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (new FileInfo(file).Length > context.Limits.MaxFileBytes) continue;
                IReadOnlyList<string> lines;
                try
                {
                    lines = TextFile.SplitLines(TextFile.Read(file).Text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                for (int i = 0; i < lines.Count && found.Count <= MaxMentions; i++)
                {
                    if (word.IsMatch(lines[i])) found.Add($"  {context.Display(file)}:{i + 1}: {Clip(lines[i].Trim())}\n");
                }

                if (found.Count > MaxMentions) break;
            }

            if (found.Count == 0) return;
            sb.Append($"'{old}' still stands here, in comments, strings, markup or as another symbol. Change what means the renamed one:\n");
            foreach (var place in found.Take(MaxMentions)) sb.Append(place);
            if (found.Count > MaxMentions) sb.Append("  ... and more (grep)\n");
        }

        static string Clip(string text) => text.Length <= 120 ? text : text.Substring(0, 117) + "...";
    }
}
