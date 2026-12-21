using System;
using System.IO;
using System.Linq;
using System.Text;
using NexaCoder.Core.Build;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// What NexaCoder itself knows about the session: the changed files, the last build or test, the open todo items. It goes
    /// under a summary the model wrote, because a small model's summary often leaves out or invents exactly these.
    /// </summary>
    internal static class SessionFacts
    {
        const int MaxFiles = 30;
        const int MaxReportLines = 6;

        /// <summary>The facts as short lines, or null when there are none.</summary>
        public static string? Build(AgentSession session, ToolContext context, UndoManager undo)
        {
            var sb = new StringBuilder();
            var files = undo.ChangedFiles();
            if (files.Count > 0)
            {
                sb.Append("Files changed in this session (lines added and removed since before the first change):\n");
                foreach (var file in files.Take(MaxFiles)) sb.Append("- ").Append(Describe(file, context)).Append('\n');
                if (files.Count > MaxFiles) sb.Append($"- ... and {files.Count - MaxFiles} more\n");
            }

            var state = context.Verification;
            if (state.LastReport is { } report && state.LastJob is { } job)
            {
                int version = job.IsTest ? state.TestedVersion : state.BuiltVersion;
                bool stale = job.IsDefaultTarget && context.Backups.ChangedSince(version).Any(VerificationState.IsBuildInput);
                sb.Append(job.IsTest ? "Last test run" : "Last build").Append(stale ? " (files changed since then)" : "").Append(":\n");
                foreach (var line in report.Text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Take(MaxReportLines))
                {
                    sb.Append("  ").Append(line.Length > 200 ? line.Substring(0, 200) + "..." : line).Append('\n');
                }
            }

            if (session.Todos.HasOpen && session.Todos.Turn == session.Turns) sb.Append("Your todo list:\n").Append(session.Todos.Render()).Append('\n');
            return sb.Length == 0 ? null : sb.ToString().TrimEnd();
        }

        static string Describe(ChangedFile file, ToolContext context)
        {
            var display = context.Display(file.Target);
            if (!file.Exists) return display + (file.Original is null ? " (created, then deleted)" : " (deleted)");
            try
            {
                var diff = file.Diff(display, maxLines: 1);
                return $"{display} ({(file.Original is null ? "new, " : "")}+{diff.Added} -{diff.Removed})";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return display;
            }
        }
    }
}
