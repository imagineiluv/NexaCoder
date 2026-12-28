using System;

namespace NexaCoder.Core.Text
{
    public static class PromptInput
    {
        /// <summary>Classifies trimmed chat input before dispatching a slash command.</summary>
        public static bool IsSlashCommand(string input) =>
            input.StartsWith("/", StringComparison.Ordinal) &&
            !input.StartsWith("//", StringComparison.Ordinal) &&
            !input.StartsWith("/*", StringComparison.Ordinal);
    }
}
