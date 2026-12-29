using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Keeps the prompt inside the context window. Pruning happens rarely and in one large batch, so the
    /// server's prompt cache (llama.cpp / vLLM prefix cache) stays valid between steps.
    /// </summary>
    /// <remarks>
    /// Order: (0) reads of files that were edited later, already at half of the budget: what they show is no longer true
    /// and misleads the model when it copies old_string from them; (1) old tool output is replaced by a marker and (2) long old assistant text is shortened; the model can
    /// get both back by running the tool again. Only when that is not enough do older turns have to go: the agent
    /// then summarizes them (<see cref="Compactor"/>), or, with agent.compaction "drop" or when summarizing fails,
    /// drops them (<see cref="DropOldTurns"/>).
    /// </remarks>
    public static class ContextPruner
    {
        public const string PrunedMarker = "[old tool output removed to save context; run the tool again if you need it]";

        /// <summary>Between the marker and the line that said what was wrong.</summary>
        public const string GistLabel = "\nIt said: ";
        /// <summary>Before a new result of which only the beginning fits; the file of a read then does not count as shown.</summary>
        public const string CutMarker = "[only the beginning: all of it does not fit into the context] ";
        const string CutNote = "\n[cut here; ask for the part you need: read with offset and limit, or a narrower search]";
        const int MinCutChars = 1200;

        /// <summary>Outdated reads go once the history passes this share of the budget (or agent.pruneThreshold, if lower).</summary>
        const double OutdatedThreshold = 0.5;

        /// <summary>... and only when together they are worth it: every change of old messages costs the server its prompt cache.</summary>
        const double MinOutdatedShare = 0.05;

        /// <summary>
        /// Up to about this many tokens a small model follows a conversation as well as a larger one does. The lower threshold of
        /// its profile is for more than that: with a budget of 4,000 tokens, half of it is one file and what goes with it, and a
        /// model that has to see two files at once reads them in turn until its steps are used up.
        /// </summary>
        const int FollowedTokens = 8000;

        /// <summary>The result of <see cref="Prune"/>: history tokens now in use, and the most that may stay.</summary>
        public readonly struct PruneResult
        {
            public PruneResult(int freed, int used, int limit)
            {
                Freed = freed;
                Used = used;
                Limit = limit;
            }

            public int Freed { get; }
            public int Used { get; }
            public int Limit { get; }

            /// <summary>True when older turns have to be summarized or dropped.</summary>
            public bool OverLimit => Used > Limit;
        }

        public static int Budget(NexaConfig config, int fixedTokens) =>
            Math.Max(1024, config.Llm.ContextWindow - config.Llm.ReservedOutputTokens - fixedTokens);

        /// <summary>Whether <see cref="Prune"/> would take something out of the conversation before the next request.</summary>
        internal static bool IsFull(AgentSession session, NexaConfig config, int budget)
        {
            double scale = Scale(session);
            return session.History.Sum(m => (int)(TokenEstimator.Estimate(m) * scale)) >= budget * Shares(config, budget).Threshold;
        }

        /// <summary>Removes old tool output and shortens old assistant text when the history nears the budget.</summary>
        public static PruneResult Prune(AgentSession session, NexaConfig config, int fixedTokens, IAgentObserver observer, bool force = false)
        {
            var history = session.History;
            double scale = Scale(session);
            int budget = Budget(config, fixedTokens);
            var sizes = history.Select(m => (int)(TokenEstimator.Estimate(m) * scale)).ToList();
            int used = sizes.Sum();

            // When the server rejected the prompt, our budget is evidently too optimistic: aim for half of what we sent.
            var (threshold, keep) = Shares(config, budget);
            int target = force ? Math.Min(budget / 2, used / 2) : (int)(budget * keep);
            int limit = force ? target : (int)(budget * 0.9);
            bool full = force || used >= budget * threshold;
            if (!full && used < budget * OutdatedThreshold) return new PruneResult(0, used, limit);

            int before = used;
            int protectFrom = ProtectFrom(history, sizes, budget, force);

            // 0. Reads of files that were edited since.
            var outdated = OutdatedReads(history, protectFrom);
            if (!full && outdated.Sum(o => sizes[o.Index]) < budget * MinOutdatedShare) return new PruneResult(0, used, limit);
            foreach (var (index, path) in outdated)
            {
                history[index].Content = OutdatedMarker(path);
                history[index].Pruned = true;
                used = Resize(history, sizes, index, used, scale);
            }

            if (!full)
            {
                observer.OnNotice($"Context pruned: ~{before - used:N0} tokens of reads from before later edits freed (~{used:N0} of {budget:N0} in use).");
                return new PruneResult(before - used, used, limit);
            }

            // 1. Replace old tool output and old attached files, oldest first.
            for (int i = 0; i < protectFrom && used > target; i++)
            {
                var m = history[i];
                bool attached = m.Role == Roles.User && m.Kind == MessageKind.Attachment;
                bool window = WindowPictures.Is(m);
                if ((m.Role != Roles.Tool && !attached && !window) || m.Pruned) continue;
                var marker = attached ? Mentions.PrunedMarker(m.Content) : window ? WindowPictures.Gone : Marker(history, i);
                if ((m.Content?.Length ?? 0) <= marker.Length && m.Images is null) continue;
                m.Content = marker;
                m.Images = null;
                m.Pruned = true;
                used = Resize(history, sizes, i, used, scale);
            }

            // 2. Shorten long old assistant text.
            for (int i = 0; i < protectFrom && used > target; i++)
            {
                var m = history[i];
                if (m.ReasoningStays && m.Reasoning is not null)
                {
                    m.Reasoning = null; // it goes to the server with every request (DeepSeek V4, GLM-5.3), and nobody reads it again
                    used = Resize(history, sizes, i, used, scale);
                }

                if (used <= target || m.Role != Roles.Assistant || m.Content is null || m.Content.Length <= 1200) continue;
                m.Content = m.Content.Substring(0, 600) + "\n...[truncated to save context]";
                m.Reasoning = null;
                used = Resize(history, sizes, i, used, scale);
            }

            // 3. The newest results alone do not fit: the beginning of the longest ones stays.
            int most = force ? target : budget;
            foreach (int i in Enumerable.Range(protectFrom, history.Count - protectFrom).Where(i => history[i].Role == Roles.Tool && !history[i].Pruned).OrderByDescending(i => sizes[i]).ToList())
            {
                var content = history[i].Content;
                if (used <= most || content is null || content.Length < MinCutChars) break;
                int chars = Math.Max(MinCutChars / 2, (int)(content.Length * (double)Math.Max(0, sizes[i] - (used - most)) / sizes[i]) - CutMarker.Length - CutNote.Length);
                if (chars >= content.Length) continue;
                int line = content.LastIndexOf('\n', chars);
                history[i].Content = (content.StartsWith(CutMarker, StringComparison.Ordinal) ? "" : CutMarker) + content.Substring(0, line > chars / 2 ? line : chars) + CutNote;
                used = Resize(history, sizes, i, used, scale);
            }

            int freed = before - used;
            if (freed > 0) observer.OnNotice($"Context pruned: ~{freed:N0} tokens of old tool output freed (~{used:N0} of {budget:N0} in use).");
            return new PruneResult(freed, used, limit);
        }

        /// <summary>A window in which a few files read at once push out all that was read before.</summary>
        internal static bool IsTight(int budget) => budget < FollowedTokens;

        /// <summary>The share of the budget from which on old tool output goes, and the share that may stay then.</summary>
        internal static (double Threshold, double Keep) Shares(NexaConfig config, int budget)
        {
            var profile = ModelProfile.For(config);
            if (config.Agent.PruneThreshold is null && profile == ModelProfile.Small && budget < FollowedTokens) return (0.85, 0.75);
            return (config.Agent.PruneThreshold ?? profile.PruneThreshold, 0.5);
        }

        public static string OutdatedMarker(string path) => $"[outdated: {path} was edited after this read; read it again if you need it]";

        // The first line of a read result, and of the result of a tool that changed a file.
        static readonly Regex ReadHeader = new(@"^(?<path>.+?) \(lines (?<from>\d{1,9})-(?<to>\d{1,9}) of \d+\)", RegexOptions.CultureInvariant);
        static readonly Regex ChangeHeader = new(@"^(?:Edited|Created) (?<path>.+?) \([+\d]", RegexOptions.CultureInvariant);
        static readonly HashSet<string> ChangeTools = new(StringComparer.Ordinal) { "edit", "write", "replace_symbol" };

        /// <summary>Read results before <paramref name="end"/> whose file a later tool call changed, oldest first.</summary>
        internal static List<(int Index, string Path)> OutdatedReads(IReadOnlyList<ChatMessage> history, int end)
        {
            var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<(int, string)>();
            for (int i = history.Count - 1; i >= 0; i--)
            {
                var m = history[i];
                if (m.Role != Roles.Tool || m.Pruned || m.Content is null || m.ToolName is null) continue;
                var tool = ToolRegistry.CanonicalName(m.ToolName);
                if (ChangeTools.Contains(tool))
                {
                    if (ChangeHeader.Match(m.Content) is { Success: true } change) changed.Add(change.Groups["path"].Value);
                }
                else if (tool == "read" && i < end && ReadHeader.Match(m.Content) is { Success: true } read)
                {
                    var path = read.Groups["path"].Value;
                    if (changed.Contains(path) && m.Content.Length > OutdatedMarker(path).Length) result.Add((i, path));
                }
            }

            result.Reverse();
            return result;
        }

        /// <summary>The file and the lines ("src/A.cs (lines 1-20 of 80)") that the result of a read shows; null when it shows none.</summary>
        internal static (string Path, int From, int To)? ReadLines(string result) =>
            ReadHeader.Match(result) is { Success: true } read ? (read.Groups["path"].Value, int.Parse(read.Groups["from"].Value, CultureInfo.InvariantCulture), int.Parse(read.Groups["to"].Value, CultureInfo.InvariantCulture)) : null;

        /// <summary>The files, as shown to the model, that a read in the history still has the text of.</summary>
        internal static HashSet<string> FilesShown(IReadOnlyList<ChatMessage> history) =>
            new(history.Where(m => m.Role == Roles.Tool && !m.Pruned && m.Content is not null && m.ToolName is not null && ToolRegistry.CanonicalName(m.ToolName) == "read")
                .Select(m => ReadHeader.Match(m.Content!)).Where(m => m.Success).Select(m => m.Groups["path"].Value), StringComparer.OrdinalIgnoreCase);

        /// <summary>What stays of a result that leaves the conversation: that it was there and, of a build or a test, the first line that said what was wrong.</summary>
        static string Marker(IReadOnlyList<ChatMessage> history, int index) => PrunedMarker + (ToolGist.Of(history, index) is { } gist ? GistLabel + gist : "");

        /// <summary>Takes away only as much of the tool output as is too much, the oldest first, also of the newest messages.</summary>
        public static PruneResult CutToolOutput(AgentSession session, NexaConfig config, int fixedTokens, int limit)
        {
            var history = session.History;
            double scale = Scale(session);
            var sizes = history.Select(m => (int)(TokenEstimator.Estimate(m) * scale)).ToList();
            int used = sizes.Sum(), before = used;
            for (int i = 0; i < history.Count && used > limit; i++)
            {
                var m = history[i];
                if (m.Role != Roles.Tool || m.Pruned || m.Content is not { } content || content.Length <= PrunedMarker.Length) continue;
                double stays = (sizes[i] - (used - limit) - 50) / (double)Math.Max(1, sizes[i]);
                bool whole = stays < 0.3;
                m.Content = whole ? Marker(history, i) : (content.StartsWith(CutMarker, StringComparison.Ordinal) ? "" : CutMarker) + content.Substring(0, (int)(content.Length * stays));
                m.Pruned = whole;
                used = Resize(history, sizes, i, used, scale);
            }

            return new PruneResult(before - used, used, limit);
        }

        /// <summary>
        /// Drops whole old turns (a user message up to the next one, never the current turn) until the history is
        /// below <paramref name="limit"/>. Returns the estimated tokens freed.
        /// </summary>
        public static int DropOldTurns(AgentSession session, NexaConfig config, int fixedTokens, int limit, IAgentObserver observer, bool force = false)
        {
            var history = session.History;
            double scale = Scale(session);
            int budget = Budget(config, fixedTokens);
            var sizes = history.Select(m => (int)(TokenEstimator.Estimate(m) * scale)).ToList();
            int used = sizes.Sum();
            int before = used;
            int protectFrom = ProtectFrom(history, sizes, budget, force);
            int turns = 0;

            while (used > limit && history.Count > 1 && history[0].Role == Roles.User)
            {
                int nextUser = history.FindIndex(1, m => m.Role == Roles.User);
                if (nextUser < 0 || nextUser >= protectFrom) break;
                for (int i = 0; i < nextUser; i++) used -= sizes[i];
                history.RemoveRange(0, nextUser);
                sizes.RemoveRange(0, nextUser);
                protectFrom -= nextUser;
                turns++;
            }

            int freed = before - used;
            if (freed > 0) observer.OnNotice($"Dropped {turns} old turn{(turns == 1 ? "" : "s")}: ~{freed:N0} tokens freed (~{used:N0} of {budget:N0} in use).");
            return freed;
        }

        /// <summary>Prunes, then drops old turns if that is not enough (no summaries). Returns the tokens freed.</summary>
        public static int MaybePrune(AgentSession session, NexaConfig config, int fixedTokens, IAgentObserver observer, bool force = false)
        {
            var result = Prune(session, config, fixedTokens, observer, force);
            int dropped = result.OverLimit ? DropOldTurns(session, config, fixedTokens, result.Limit, observer, force) : 0;
            return result.Freed + dropped;
        }

        internal static double Scale(AgentSession session) => Compat.Clamp(session.EstimateScale, 0.5, 3.0);

        /// <summary>
        /// The most recent part of the conversation is never pruned: about 30% of the budget and at least 4 messages,
        /// or only the newest message when forced.
        /// </summary>
        static int ProtectFrom(List<ChatMessage> history, List<int> sizes, int budget, bool force)
        {
            int minProtected = force ? 1 : 4;
            int protectFrom = history.Count;
            int tail = 0;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                tail += sizes[i];
                if (history.Count - i > minProtected && (force || tail > budget * 0.3)) break;
                protectFrom = i;
            }

            return protectFrom;
        }

        static int Resize(List<ChatMessage> history, List<int> sizes, int i, int used, double scale)
        {
            int size = (int)(TokenEstimator.Estimate(history[i]) * scale);
            used -= sizes[i] - size;
            sizes[i] = size;
            return used;
        }
    }
}
