using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <summary>
    /// What a review looks at, given to it with its task: what the user asked for and what was changed for it. A reviewer that has to find
    /// the changes itself uses a third of its steps for that, and a local model on a small PC takes a minute for each.
    /// </summary>
    internal static class ReviewedChanges
    {
        const int MostChanges = 8000;
        const int MostRequest = 3000;
        const int MostEarlier = 300;

        /// <summary>The changes of the whole session with the requests they were made for, or null when nothing is changed.</summary>
        public static async Task<string?> OfSessionAsync(ToolContext context, Func<int, string?> requestOf, CancellationToken cancellationToken)
        {
            var files = ChangedFile.In(context.Backups);
            if (await DiffsAsync(files, context, cancellationToken) is not { } changes) return null;
            var requests = files.SelectMany(f => f.Turns).Distinct().OrderBy(t => t).Select(requestOf).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
            var asked = requests.Select((r, i) => Short(r!, i == requests.Count - 1 ? MostOfRequest(context) : MostEarlier)).ToList();
            if (asked.Count > 1) asked = asked.Select((r, i) => $"{i + 1}. {r}").ToList();
            return (asked.Count == 0 ? "" : "[What the user asked for]\n" + string.Join("\n", asked) + "\n\n") + changes;
        }

        /// <summary>The same for the request the main agent works on now, which has a review done before it finishes.</summary>
        public static async Task<string?> OfRequestAsync(ToolContext context, string? request, CancellationToken cancellationToken)
        {
            if (await DiffsAsync(ChangedFile.In(context.Backups, context.Backups.CurrentTurn), context, cancellationToken) is not { } changes) return null;
            return (string.IsNullOrWhiteSpace(request) ? "" : "[What the user asked for]\n" + Short(request!, MostOfRequest(context)) + "\n\n") + changes;
        }

        static int MostOfRequest(ToolContext context) => Math.Min(MostRequest, Math.Max(MostEarlier, context.Config.Llm.ContextWindow / 8));

        static async Task<string?> DiffsAsync(IReadOnlyList<ChangedFile> files, ToolContext context, CancellationToken cancellationToken)
        {
            // About a third of a small window: the reviewer also has to read the code around them.
            int room = Math.Min(MostChanges, context.Config.Llm.ContextWindow / 2);
            var diffs = new StringBuilder();
            var left = new List<string>();
            foreach (var file in files.OrderBy(f => BugReproduction.IsTestFile(context.Display(f.Target))))
            {
                var display = context.Display(file.Target);
                if (await context.AuthorizeAsync("read", file.Target, $"Read {display}", null, cancellationToken) is not null)
                {
                    left.Add(display);
                    continue;
                }

                try
                {
                    var text = file.Diff(display).Text.TrimEnd();
                    if (text.Length == 0) continue; // changed, and changed back
                    if (diffs.Length + text.Length > room) left.Add(display);
                    else diffs.Append(text).Append('\n');
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    left.Add(display);
                }
            }

            if (diffs.Length == 0 && left.Count == 0) return null;
            if (left.Count > 0) diffs.Append($"Changed too, but not shown here: {string.Join(", ", left)}. Look at them with the changes tool (all: true, path).\n");
            return "[What was changed for it]\n" + diffs.ToString().TrimEnd();
        }

        static string Short(string text, int max)
        {
            text = text.Trim();
            return text.Length <= max ? text : text.Substring(0, max) + "...";
        }
    }
}
