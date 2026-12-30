using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// The answer to a change of a file that was not read, or that is another one by now. "Read it first" costs one step for the call that is refused and one for
    /// the read, and an 8B model ran into it 9 times in 38 runs; so the answer is the read.
    /// </summary>
    static class Unread
    {
        const int MaxLines = 200;

        /// <param name="refusal">What <see cref="FileTracker.CheckBeforeWrite"/> says, for a file that is too long to be shown with it.</param>
        /// <param name="symbol">The declaration that was to be replaced: of a long file only that is shown.</param>
        /// <param name="next">What to do then; null: to send the call again.</param>
        public static async Task<ToolResult> RefuseAsync(ToolContext context, string full, string refusal, CancellationToken cancellationToken, string? symbol = null, string? next = null)
        {
            // Only a trial of the call (a vote, or whether it changes anything): the model does not get this answer, so the file must not count as read.
            if (context.Previews is not null) return ToolResult.Error(refusal);
            var display = context.Display(full);
            bool known = context.Tracker.HasRead(full);
            var file = TextFile.Read(full);
            bool isShort = TextFile.SplitLines(file.Text).Count <= MaxLines;
            if (!isShort && symbol is null) return ToolResult.Error(refusal + (next is null ? "" : " Then " + next));

            var args = new JsonObject { ["path"] = full };
            if (!isShort) args["symbol"] = symbol;
            var shown = await new ReadTool().ExecuteAsync(new ToolArgs(args), context, cancellationToken);
            if (shown.IsError) return ToolResult.Error(refusal + (next is null ? "" : " Then " + next));

            context.Stats.Count(AgentStats.EditShownFirst);
            return ToolResult.Error($"Nothing was changed: {(known ? $"{display} is not as you read it, it changed on disk since then" : $"you did not read {display}")}. This is what it has now, you need not read it:\n{shown.Output}\n" +
                                    (next is null ? "Compare your code with it. Keep what has to stay, correct your call where it is wrong, and send it again." : char.ToUpperInvariant(next[0]) + next.Substring(1)));
        }
    }
}
