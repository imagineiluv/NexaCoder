using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// The check of the changes before a request ends (agent.selfReview), beside the conversation: one reply, from the request and the changes alone.
    /// For a conversation that has no room for it. There the model read the files again to check, the room for them was made by summarizing, and what
    /// was finished after nine minutes was cut off after fifteen; in 18 runs it changed nothing after such a check.
    /// </summary>
    static class ReviewInOneReply
    {
        /// <summary>
        /// For a model that thinks first; the reply itself is a few lines. A 30B that found what was wrong had said it after 500 to 920 tokens. What took it
        /// longer was mostly right, missed or made up, and the user waits for an answer that is there already.
        /// </summary>
        const int MaxTokens = 1000;

        static readonly Regex Wrong = new(@"^\W*WRONG\b\W*", RegexOptions.CultureInvariant);

        internal static string Prompt(string request, string changes, string? rules) =>
            "Before a change to a program is handed over, check it against the request. You cannot read files now: judge by what is here.\n\nThe request:\n" + request.Trim() +
            "\n\nThe change:\n" + changes.TrimEnd() + "\n\n" + (rules is null ? "" : rules + "\n\n") +
            "Look for: a part of the request that is not done, a wrong condition or value, a value that can be negative, zero, empty or there twice, callers that were not updated. " +
            "Leave out style, tests and what nobody asked for.\n" +
            "If everything is right, reply with only: OK. Otherwise reply with WRONG and, in at most five lines, the file, the line, an example value, what comes out and what the request asks for.";

        /// <summary>What is wrong with the changes; null when nothing is, or when the reply does not say.</summary>
        /// <exception cref="LlmException">The server gave no reply.</exception>
        public static async Task<string?> FindAsync(ILlmClient llm, AgentSession session, string prompt, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var response = await llm.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User(prompt) }, MaxTokens = MaxTokens, ThinkLess = true }, null, cancellationToken);
            if (response.Usage is { PromptTokens: > 0 } usage)
            {
                session.AddUsage(usage);
                observer.OnUsage(usage);
            }

            if (response.FinishReason is "length" or RepeatedText.FinishReason) return null; // it was still thinking
            var said = response.Content.Trim();
            var wrong = Wrong.Match(said);
            return wrong.Success && said.Length > wrong.Length ? said.Substring(wrong.Length) : null;
        }

        /// <summary>For the conversation, which knows more: a check without the files can be wrong itself.</summary>
        internal static string Note(string found) =>
            "[review] Before you finish: a check of your changes against the request, made without seeing the other files, says this is wrong:\n\n" + found +
            "\n\nIf that is so, fix it now with the tools, then build and test. If it is not, or the request does not ask for it, change nothing for it and give your answer.";
    }
}
