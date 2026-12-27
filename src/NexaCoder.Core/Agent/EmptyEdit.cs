using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A change that would leave the file as it is. An 8B model sent 45 of them in two days, with the old code once more as the new one; told so, it sent the
    /// same again at once in 20 cases, for the call it copies from is the newest in its context then. Asked the same once more without that call, it
    /// goes on with something else. So the reply is dropped, and another one is asked for.
    /// </summary>
    internal static class EmptyEdit
    {
        /// <summary>How often another reply is asked for in one step, and in one request.</summary>
        public const int PerStep = 2, PerRequest = 8;

        /// <summary>Whether the first call of a reply is such a change; a later one can depend on what those before it do.</summary>
        public static async Task<bool> IsFirstAsync(ChatResponse response, ToolRegistry tools, ToolContext context, CancellationToken cancellationToken)
        {
            if (response.ToolCalls.Count == 0 || tools.Find(response.ToolCalls[0].Name) is not { } tool || !EditVote.EditTools.Contains(tool.Name)) return false;
            var trial = context.ForPreview(new List<ChangePreview>(), onlyCompares: true);
            try
            {
                await tool.ExecuteAsync(EditVote.Arguments(response.ToolCalls[0], tools, context), trial, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or ToolArgException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false; // it fails for another reason, and the model is told which
            }

            return trial.Stats[AgentStats.EditUnchanged] > 0;
        }
    }
}
