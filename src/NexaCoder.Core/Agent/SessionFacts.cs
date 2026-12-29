using System;
using System.Collections.Generic;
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
        const int MaxDiffChars = 2000;
        const int MaxOpenChars = 1500;

        /// <summary>The facts as short lines, or null when there are none.</summary>
        /// <param name="open">What the changes of the request in progress leave open, as far as it can be seen in them.</param>
        /// <param name="compiles">Whether the files that request changed compile.</param>
        /// <param name="read">What the files that were read have, a line for each.</param>
        public static string? Build(AgentSession session, ToolContext context, UndoManager undo, string? open = null, string? compiles = null, string? read = null)
        {
            var sb = new StringBuilder();
            var files = undo.ChangedFiles();
            if (files.Count > 0)
            {
                sb.Append("Files changed in this session (lines added and removed since before the first change):\n");
                foreach (var file in files.Take(MaxFiles)) sb.Append("- ").Append(Describe(file, context)).Append('\n');
                if (files.Count > MaxFiles) sb.Append($"- ... and {files.Count - MaxFiles} more\n");
                if (Changes(files, context) is { } changes) sb.Append("What these changes are, whatever they were meant to be:\n").Append(changes).Append('\n');
                if (compiles is not null) sb.Append(compiles).Append('\n');
                if (open is not null) sb.Append("Found in them, and still open:\n").Append(open.Length > MaxOpenChars ? open.Substring(0, MaxOpenChars) + "..." : open).Append('\n');
            }

            var state = context.Verification;
            if (state.LastReport is { } report && state.LastJob is { } job)
            {
                bool stale = !state.LastReportIsCurrent(context.Backups);
                sb.Append(job.IsTest ? "Last test run" : "Last build").Append(job.IsTest && !job.IsFullTestScope ? " (scoped)" : "").Append(stale ? " (not current verification)" : "").Append(":\n");
                foreach (var line in report.Text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Take(MaxReportLines))
                {
                    sb.Append("  ").Append(line.Length > 200 ? line.Substring(0, 200) + "..." : line).Append('\n');
                }

                // It went away with the messages: without it the model trusts a wrong test of its own again.
                if (!stale && NextStep.IsOn(context.Config) && new NextStep(context).Failure() is { } next) sb.Append(next).Append('\n');
            }

            if (read is not null) sb.Append("Files read before, in short (read again only the lines you need):\n").Append(read).Append('\n');
            if (session.PlanInUse) sb.Append("Your todo list:\n").Append(session.Todos.Render()).Append('\n');
            return sb.Length == 0 ? null : sb.ToString().TrimEnd();
        }

        /// <summary>
        /// The changes themselves when they are short. A summary says what a change was meant to do ("compares without case
        /// now"), and the model then looks for the cause anywhere but there.
        /// </summary>
        static string? Changes(IReadOnlyList<ChangedFile> files, ToolContext context)
        {
            int room = Math.Min(MaxDiffChars, context.Config.Llm.ContextWindow / 6);
            var sb = new StringBuilder();
            foreach (var file in files)
            {
                try
                {
                    sb.Append(file.Diff(context.Display(file.Target), maxLines: 60).Text.TrimEnd()).Append('\n');
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }

                if (sb.Length > room) return null;
            }

            return sb.ToString().TrimEnd();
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
