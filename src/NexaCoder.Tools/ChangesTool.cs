using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools
{
    /// <summary>changes: the model looks at its own edits, also in a folder without git.</summary>
    public sealed class ChangesTool : ITool
    {
        const int MaxFiles = 50;

        public string Name => "changes";

        public string Description =>
            "Show the files you changed for the current request, with a diff. Use it to check your work before you finish. " +
            "Changes made by run_command are not included.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("Only this file or folder."), false),
            ("all", Schema.Boolean("Every change of this session, not only of the current request."), false));

        public string Summarize(ToolArgs args) => "changes" + (args.GetString("path") is { Length: > 0 } p ? " " + p : "") + (args.GetBool("all") ? " (whole session)" : "");

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            bool all = args.GetBool("all");
            var files = ChangedFile.In(context.Backups, all ? null : context.Backups.CurrentTurn);
            if (args.GetString("path") is { Length: > 0 } path)
            {
                var scope = context.ResolvePath(path).TrimEnd(Path.DirectorySeparatorChar);
                files = files.Where(f => PathUtil.Comparer.Equals(f.Target, scope) || f.Target.StartsWith(scope + Path.DirectorySeparatorChar, PathUtil.Comparison)).ToList();
            }

            if (files.Count == 0)
            {
                return ToolResult.Ok(all ? "No files were changed in this session." : "No files were changed for this request. Set all to true for earlier requests.");
            }

            var list = new StringBuilder($"{files.Count} changed file{(files.Count == 1 ? "" : "s")}:\n");
            var diffs = new StringBuilder();
            int room = Math.Max(2000, context.Limits.ToolOutputMaxChars - 4000), omitted = 0;
            foreach (var file in files.Take(MaxFiles))
            {
                var display = context.Display(file.Target);
                var denied = await context.AuthorizeAsync("read", file.Target, $"Read {display}", null, cancellationToken);
                if (denied is not null)
                {
                    list.Append("- ").Append(display).Append(" (not shown: ").Append(denied).Append(")\n");
                    continue;
                }

                try
                {
                    var diff = file.Diff(display);
                    var state = !file.Exists ? "deleted, " : file.Original is null ? "new, " : "";
                    list.Append($"- {display} ({state}+{diff.Added} -{diff.Removed})\n");
                    if (diffs.Length + diff.Text.Length > room) omitted++;
                    else diffs.Append('\n').Append(diff.Text.TrimEnd()).Append('\n');
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    list.Append("- ").Append(display).Append(" (cannot be read: ").Append(ex.Message).Append(")\n");
                }
            }

            if (files.Count > MaxFiles) list.Append($"- ... and {files.Count - MaxFiles} more\n");
            if (omitted > 0) diffs.Append($"\n{omitted} diff{(omitted == 1 ? " was" : "s were")} left out for length; set path to see one file.\n");
            return ToolResult.Ok((list.ToString() + diffs).TrimEnd());
        }
    }
}
