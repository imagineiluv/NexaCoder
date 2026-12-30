using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    public enum CompactMode
    {
        /// <summary>The history is close to the context window: keep about 30% of the budget of recent messages.</summary>
        Auto,

        /// <summary>The server rejected the prompt as too long: keep only the newest step.</summary>
        Forced,

        /// <summary>/compact between turns: summarize everything.</summary>
        Manual,
    }

    /// <summary>
    /// Replaces the older part of the conversation with a summary written by the model, so a long task can go on
    /// without forgetting what was asked and done. Used when removing old tool output is not enough, and by /compact.
    /// </summary>
    public static class Compactor
    {
        public const string SummaryHeader =
            "[Summary of the earlier conversation, written to save context. Files may have changed since; read them again before editing them.]";

        public const string CurrentRequestHeader = "[The user's current request, verbatim]";

        public const string FactsHeader = "[Recorded by NexaCoder; when the summary says otherwise, this is right]";

        /// <summary>Over the facts that took the place of a summary (see <see cref="Kept"/>).</summary>
        internal const string RecordHeader = "[What was done so far for this request, recorded by NexaCoder]";

        const int MaxSummaryChars = 12_000;
        const int MaxCalls = 8;
        const int MinSummarized = 1500;
        const int MinRecorded = 500; // it takes no time

        const string SystemText = "You summarize coding sessions between a user and a coding assistant. You never call tools.";

        internal const string Instructions =
            "Write a summary of the conversation above for the coding assistant that will continue it. It will see only your summary " +
            "and the newest messages, so include everything it needs, under these headings:\n" +
            "1. Task: what the user asked for, using their exact words for names, paths, requirements and constraints. Include later changes to the request.\n" +
            "2. Done: files created, changed or deleted (paths and what changed), commands run, build and test results.\n" +
            "3. Facts: what was learned about the code that is still needed (types, members, file locations, conventions, exact error messages).\n" +
            "4. State: what works, what still fails, open questions, anything the user has to decide.\n" +
            "5. Next: the remaining steps, if the task is not finished.\n" +
            "Be concise and specific, with short bullet points. Do not invent anything. Reply with the summary only.";

        /// <summary>Returns the estimated number of tokens freed, or 0 when nothing was summarized (the user gets a notice why).</summary>
        /// <param name="facts">What is known for sure, for the summary and the number of messages it takes the place of.</param>
        /// <param name="factsAlone">Not to ask the model when all that goes away belongs to the request in progress: the facts and the request say what a summary would.</param>
        /// <param name="neverAsk">The same, and 0 when that is not so: the model was asked and gave nothing, or is not to be asked.</param>
        public static async Task<int> CompactAsync(
            AgentSession session,
            ILlmClient llm,
            NexaConfig config,
            int fixedTokens,
            IAgentObserver observer,
            CompactMode mode,
            CancellationToken cancellationToken,
            Func<string, int, Task<string?>>? facts = null,
            bool factsAlone = false,
            bool neverAsk = false)
        {
            var history = session.History;
            double scale = Compat.Clamp(session.EstimateScale, 0.5, 3.0);
            var sizes = history.Select(m => (int)(TokenEstimator.Estimate(m) * scale)).ToList();
            int budget = ContextPruner.Budget(config, fixedTokens);

            int split = mode switch
            {
                CompactMode.Manual => history.Count,
                CompactMode.Forced => FindSplit(history, sizes, keepTokens: 0),
                _ => FindSplit(history, sizes, keepTokens: (int)(budget * 0.3)),
            };

            // Re-summarizing a lone summary, or a part too small to matter, frees nothing.
            int partTokens = sizes.Take(split).Sum();
            bool onlySummary = split == 1 && history[0].Kind == MessageKind.Summary;
            factsAlone = ((factsAlone && facts is not null) || neverAsk) && mode != CompactMode.Manual && Kept(history.Take(split).ToList(), session.Turns) is not null;
            if (split < 1 || (neverAsk && !factsAlone) || (onlySummary && !factsAlone) || (mode != CompactMode.Manual && partTokens < (factsAlone ? MinRecorded : MinSummarized)))
            {
                if (mode == CompactMode.Manual) observer.OnNotice("Nothing to summarize yet.");
                return 0;
            }

            var part = history.GetRange(0, split);
            if (factsAlone)
            {
                var record = new StringBuilder(SummaryHeader).Append('\n').Append(Kept(part, session.Turns)).Append(RecordHeader).Append('\n');
                if (facts is not null && await facts("", split) is { Length: > 0 } has) record.Append(has).Append('\n');
                return Replace(record.Append(Calls(part, all: facts is null)).ToString().TrimEnd(), onlyWhenSmaller: true);
            }

            int window = config.Llm.ContextWindow - config.Llm.ReservedOutputTokens - TokenEstimator.Estimate(SystemText + Instructions) - 200;
            if (mode == CompactMode.Forced) window /= 2; // the server's real limit is evidently lower than configured
            var transcript = RenderTranscript(part, Math.Max(512, (int)(window / scale)));

            observer.OnNotice($"Summarizing {split} earlier message{(split == 1 ? "" : "s")} (~{partTokens:N0} tokens) to free context...");
            var request = new ChatRequest
            {
                Messages = new[]
                {
                    ChatMessage.System(SystemText),
                    ChatMessage.User("Conversation so far:\n\n" + transcript + "\n\n---\n" + Instructions),
                },
                Tools = Array.Empty<ToolDefinition>(),
                MaxTokens = config.Llm.ReservedOutputTokens,
            };

            ChatResponse response;
            try
            {
                response = await llm.CompleteAsync(request, null, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (LlmException ex)
            {
                observer.OnNotice("Could not summarize the conversation: " + ex.Message);
                return 0;
            }

            var summary = (response.Content.Length > 0 ? response.Content : response.RawContent ?? "").Trim();
            if (summary.Length < 20)
            {
                observer.OnNotice("The model returned no usable summary.");
                return 0;
            }

            if (summary.Length > MaxSummaryChars) summary = summary.Substring(0, MaxSummaryChars) + "\n...[summary truncated]";

            var text = new StringBuilder(SummaryHeader).Append('\n').Append(summary);
            if (facts is not null && await facts(summary, split) is { Length: > 0 } known) text.Append("\n\n").Append(FactsHeader).Append('\n').Append(known);
            return Replace(text.ToString(), onlyWhenSmaller: false);

            int Replace(string with, bool onlyWhenSmaller)
            {
                bool requestKept = history.Skip(split).Any(m => m.Role == Roles.User && m.Kind == MessageKind.Normal);
                if (mode != CompactMode.Manual && !requestKept && !string.IsNullOrWhiteSpace(session.CurrentRequest))
                {
                    // The turn in progress started in the summarized part: keep the request word for word.
                    with += "\n\n" + CurrentRequestHeader + "\n" + session.CurrentRequest!.Trim();
                }

                var message = ChatMessage.User(with, MessageKind.Summary);
                message.Turn = part.Max(m => m.Turn); // /undo cannot take back the conversation of a turn that was summarized
                int summaryTokens = (int)(TokenEstimator.Estimate(message) * scale);
                if (onlyWhenSmaller && summaryTokens >= (neverAsk || mode == CompactMode.Forced ? partTokens : partTokens * 3 / 4)) return 0; // the server reads all of it again
                history.RemoveRange(0, split);
                history.Insert(0, message);
                session.Summaries++;

                int freed = Math.Max(0, partTokens - summaryTokens);
                observer.OnNotice(onlyWhenSmaller
                    ? $"Replaced {split} earlier message{(split == 1 ? "" : "s")} by what NexaCoder recorded of them: ~{partTokens:N0} tokens became ~{summaryTokens:N0}."
                    : $"Summarized {split} message{(split == 1 ? "" : "s")}: ~{partTokens:N0} tokens became ~{summaryTokens:N0}.");
                return freed;
            }
        }

        /// <summary>
        /// What of the messages has to stay besides the facts: what came with the request (the rules of a skill, where its names are) and an earlier summary, without the record in
        /// it. Null when they are not all of the request in progress: what was asked and answered before it only the model can sum up.
        /// </summary>
        internal static string? Kept(IReadOnlyList<ChatMessage> part, int turn)
        {
            var kept = new StringBuilder();
            bool asked = false;
            foreach (var m in part)
            {
                if (m.Kind == MessageKind.Summary)
                {
                    var text = m.Content ?? "";
                    foreach (var header in new[] { RecordHeader, FactsHeader, CurrentRequestHeader })
                    {
                        int at = text.IndexOf(header, StringComparison.Ordinal);
                        if (at >= 0) text = text.Substring(0, at);
                    }

                    if (text.StartsWith(SummaryHeader, StringComparison.Ordinal)) text = text.Substring(SummaryHeader.Length);
                    if (!string.IsNullOrWhiteSpace(text)) kept.Append(text.Trim()).Append("\n\n");
                    asked |= m.Turn == turn;
                    continue;
                }

                if (m.Turn != turn) return null;
                if (m.Role != Roles.User) continue;
                if (m.Kind == MessageKind.Normal) asked = true;
                else if (!asked) kept.Append(Clip(m.Content, m.Kind == MessageKind.Attachment ? 300 : 3000)).Append("\n\n");
            }

            return kept.ToString();
        }

        /// <summary>The newest calls, <paramref name="all"/> or those that the facts say nothing about, with the first line of their result, and the last words of the model.</summary>
        static string Calls(IReadOnlyList<ChatMessage> part, bool all)
        {
            var lines = new List<string>();
            string? said = null;
            for (int i = 0; i < part.Count; i++)
            {
                var m = part[i];
                if (m.Role != Roles.Assistant) continue;
                if (!string.IsNullOrWhiteSpace(m.Content)) said = m.Content;
                foreach (var call in m.ToolCalls ?? Array.Empty<ToolCall>())
                {
                    if (!all && InFacts.Contains(call.Name)) continue;
                    var result = part.Skip(i + 1).TakeWhile(r => r.Role == Roles.Tool).FirstOrDefault(r => r.ToolCallId == call.Id)?.Content ?? ""; // ids can come again
                    lines.Add($"- {call.Name} {OneLine(call.Arguments, 150)}: {OneLine(result.TrimStart().Split('\n')[0], 150)}");
                }
            }

            var sb = new StringBuilder();
            if (lines.Count > 0) sb.Append(all ? "Calls and how" : "Other calls and how").Append(" their results began:\n").Append(string.Join("\n", lines.Skip(lines.Count - MaxCalls))).Append('\n');
            if (said is not null) sb.Append("You said last: ").Append(OneLine(said, 300)).Append('\n');
            return sb.ToString();
        }

        /// <summary>Files read and changed, the last build and test, the todo list (see SessionFacts).</summary>
        static readonly HashSet<string> InFacts = new(StringComparer.Ordinal) 
        {
            "read", "edit", "write", "replace_symbol", "rename_symbol", "move_symbol", "changes", "build", "test", "todo_write",
        };

        static string OneLine(string? text, int most)
        {
            var line = string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length <= most ? line : line.Substring(0, most) + "...";
        }

        /// <summary>
        /// Index of the first message to keep. The kept part starts at a user or assistant message (never between a
        /// tool call and its results) and includes the newest step, so the latest tool results stay word for word.
        /// </summary>
        internal static int FindSplit(IReadOnlyList<ChatMessage> history, IReadOnlyList<int> sizes, int keepTokens)
        {
            int last = -1;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                if (history[i].Role != Roles.Tool)
                {
                    last = i;
                    break;
                }
            }

            if (last <= 0) return 0;

            int split = history.Count;
            int tail = 0;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                tail += sizes[i];
                if (tail > keepTokens) break;
                split = i;
            }

            while (split < history.Count && history[split].Role == Roles.Tool) split++;
            return Math.Min(split, last);
        }

        /// <summary>The messages as plain text for the summarizer, shortened to fit <paramref name="maxTokens"/>.</summary>
        internal static string RenderTranscript(IReadOnlyList<ChatMessage> messages, int maxTokens)
        {
            // Tool output goes first, then assistant text; the user's own words are kept the longest.
            var limits = new[] { (4000, 2000, 1500), (3000, 1200, 500), (2000, 600, 150), (1000, 300, 0) };
            string text = "";
            foreach (var (user, assistant, tool) in limits)
            {
                text = Render(messages, user, assistant, tool);
                if (TokenEstimator.Estimate(text) <= maxTokens) return text;
            }

            // Still too long: keep the beginning (the original request) and the end (the latest work).
            int tokens = TokenEstimator.Estimate(text);
            int keep = (int)((long)text.Length * maxTokens / Math.Max(1, tokens));
            int head = keep * 3 / 10;
            int tail = keep - head;
            return text.Substring(0, head) + "\n\n...[middle of the conversation omitted]...\n\n" + text.Substring(text.Length - tail);
        }

        /// <summary>An earlier summary without the facts under it: they are out of date, and new ones will follow.</summary>
        static string? WithoutFacts(string? summary)
        {
            int start = summary?.IndexOf(FactsHeader, StringComparison.Ordinal) ?? -1;
            if (start < 0) return summary;
            int request = summary!.IndexOf(CurrentRequestHeader, start, StringComparison.Ordinal);
            return summary.Substring(0, start).TrimEnd() + (request < 0 ? "" : "\n\n" + summary.Substring(request));
        }

        static string Render(IReadOnlyList<ChatMessage> messages, int userChars, int assistantChars, int toolChars)
        {
            var sb = new StringBuilder();
            foreach (var m in messages)
            {
                switch (m.Role)
                {
                    case Roles.User:
                        var label = m.Kind switch
                        {
                            MessageKind.Summary => "EARLIER SUMMARY",
                            MessageKind.Check => "AUTOMATIC CHECK",
                            MessageKind.Note => "NOTE",
                            MessageKind.Attachment => "FILES THE USER ATTACHED",
                            _ => "USER",
                        };
                        int limit = m.Kind switch
                        {
                            MessageKind.Summary => MaxSummaryChars,
                            MessageKind.Attachment => toolChars,
                            _ => userChars,
                        };
                        sb.Append(label).Append(": ").Append(Clip(m.Kind == MessageKind.Summary ? WithoutFacts(m.Content) : m.Content, limit)).Append("\n\n");
                        break;

                    case Roles.Assistant:
                        if (!string.IsNullOrWhiteSpace(m.Content)) sb.Append("ASSISTANT: ").Append(Clip(m.Content, assistantChars)).Append("\n\n");
                        if (m.ToolCalls is not null)
                        {
                            foreach (var call in m.ToolCalls) sb.Append("ASSISTANT CALLS ").Append(call.Name).Append(' ').Append(Clip(call.Arguments, 300)).Append('\n');
                            sb.Append('\n');
                        }

                        break;

                    case Roles.Tool:
                        sb.Append("RESULT OF ").Append(m.ToolName ?? "tool").Append(": ");
                        if (m.Pruned)
                        {
                            int said = m.Content?.IndexOf(ContextPruner.GistLabel, StringComparison.Ordinal) ?? -1;
                            var has = ContextPruner.DigestIn(m.Content);
                            sb.Append("(removed earlier to save context").Append(said < 0 ? "" : "; it said: " + m.Content!.Substring(said + ContextPruner.GistLabel.Length)).Append(has is null ? ")" : "; " + has + ")");
                        }
                        else
                        {
                            var shown = toolChars > 0 ? Clip(m.Content, toolChars) : Clip(FirstLine(m.Content), 150);
                            sb.Append(shown);
                            if (ToolGist.Of(m.ToolName, m.Content) is { } gist && shown.IndexOf(gist, StringComparison.Ordinal) < 0) sb.Append("\n(it said: ").Append(gist).Append(')');
                        }

                        sb.Append("\n\n");
                        break;
                }
            }

            return sb.ToString().TrimEnd();
        }

        static string FirstLine(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int end = text!.IndexOf('\n');
            return end < 0 ? text : text.Substring(0, end).TrimEnd() + " ...";
        }

        static string Clip(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            text = text!.Trim();
            return text.Length <= max ? text : text.Substring(0, max) + $" ...[{text.Length - max:N0} more characters]";
        }
    }
}
