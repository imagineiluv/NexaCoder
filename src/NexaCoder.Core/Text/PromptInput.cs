using System;

namespace NexaCoder.Core.Text
{
    /// <summary>What the user typed or pasted at the prompt.</summary>
    public static class PromptInput
    {
        /// <summary>True for "/help"; false for code that begins with a comment ("// ...", "/// ..." or "/* ... */").</summary>
        public static bool IsSlashCommand(string input) =>
            input.StartsWith("/", StringComparison.Ordinal) && !input.StartsWith("//", StringComparison.Ordinal) && !input.StartsWith("/*", StringComparison.Ordinal);
    }
}
