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
        /// model that has to see two files at once reads them in turn until its steps are used up. So does a larger model when
        /// half of so little is taken away at once: a 30B lost the method it was about to change and made up what it says.
        /// </summary>
        const int FollowedTokens = 8000;

        /// <summary>The first line in place of the text of a file, when what the file has is still said.</summary>
        public const string DigestMarker = "[the text was removed to save context; read again only what you need of it]";

        /// <summary>What a file has is said for this many files, those read last.</summary>
        const int MaxDigests = 5;

        // "src/A.cs (lines 1-40 of 90) has: class A: ...", under a marker or in the facts of a summary.
        static readonly Regex DigestLine = new(@"^(?:- )?(?<path>[^\r\n]+?)(?: \(lines (?<from>\d{1,9})-(?<to>\d{0,9})\))? has: ", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>The result of <see cref="Prune"/>: history tokens now in use, and the most that may stay.</summary>
        public readonly struct PruneResult
        {
            public PruneResult(int freed, int used, int limit, bool uptoNewest = false)
            {
                Freed = freed;
                Used = used;
                Limit = limit;
                UptoNewest = uptoNewest;
            }

            /// <summary>Everything read before the newest step had to go, and that was enough: no summary is needed.</summary>
            public bool UptoNewest { get; }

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
        /// <param name="digest">What the lines of a file (as shown to the model, first and last line) have, in short. Null: nothing stays of a read.</param>
        public static PruneResult Prune(AgentSession session, NexaConfig config, int fixedTokens, IAgentObserver observer, bool force = false, Func<string, int, int, string?>? digest = null)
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
            var last = digest is null ? new Dictionary<string, int>() : LastReads(history);

            // 0. Reads of files that were edited since.
            var outdated = OutdatedReads(history, protectFrom);
            if (!full && outdated.Sum(o => sizes[o.Index]) < budget * MinOutdatedShare) return new PruneResult(0, used, limit);
            foreach (var (index, path) in outdated)
            {
                history[index].Content = OutdatedMarker(path) + (Digest(index) is { } now ? "\n" + now : "");
                history[index].Pruned = true;
                used = Resize(history, sizes, index, used, scale);
            }

            if (!full)
            {
                observer.OnNotice($"Context pruned: ~{before - used:N0} tokens of reads from before later edits freed (~{used:N0} of {budget:N0} in use).");
                return new PruneResult(before - used, used, limit);
            }

            // What a file has is said once, at its last read.
            for (int i = 0; digest is not null && i < history.Count; i++)
            {
                if (!history[i].Pruned || history[i].Role != Roles.Tool || DigestLine.Match(history[i].Content ?? "") is not { Success: true } said || last.TryGetValue(said.Groups["path"].Value, out int at) && at == i) continue;
                history[i].Content = PrunedMarker;
                used = Resize(history, sizes, i, used, scale);
            }

            // 1. Replace old tool output and old attached files, oldest first.
            for (int i = 0; i < protectFrom && used > target; i++) Remove(i);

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

            // 3. In a small window, what was read before the newest step as well. A summary would take it away too, costs a call of the model, and makes the same summary again:
            // an 8B model read two files in turn, and after each read the conversation was summarized, seven times.
            bool uptoNewest = digest is not null && !force && used > limit;
            for (int i = protectFrom, newest = history.FindLastIndex(m => m.Role == Roles.Assistant); uptoNewest && i < newest && used > limit; i++) Remove(i);
            bool enough = uptoNewest && used <= limit;

            // 4. The newest results alone do not fit: the beginning of the longest ones stays.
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
            return new PruneResult(freed, used, limit, enough);

            void Remove(int i)
            {
                var m = history[i];
                bool attached = m.Role == Roles.User && m.Kind == MessageKind.Attachment;
                bool window = WindowPictures.Is(m);
                if ((m.Role != Roles.Tool && !attached && !window) || m.Pruned) return;
                var marker = attached ? Mentions.PrunedMarker(m.Content) : window ? WindowPictures.Gone : Marker(history, i);
                if ((m.Content?.Length ?? 0) <= marker.Length && m.Images is null) return;
                m.Content = Digest(i) is { } has ? DigestMarker + "\n" + has : marker;
                m.Images = null;
                m.Pruned = true;
                used = Resize(history, sizes, i, used, scale);
            }

            // Only for the last read of a file, and when it is much shorter than the text.
            string? Digest(int i)
            {
                if (digest is null || history[i].Content is not { } text || ReadIn(text) is not { Success: true } read || !last.TryGetValue(read.Groups["path"].Value, out int at) || at != i) return null;
                return DigestOf(digest, read.Groups["path"].Value, Number(read, "from"), read.Groups["to"].Value == read.Groups["all"].Value ? int.MaxValue : Number(read, "to")) is { } has && 2 * has.Length < text.Length ? has : null;
            }
        }

        /// <summary>"src/A.cs (lines 1-40) has: class A: ...", or null when there is nothing to say.</summary>
        /// <param name="to">int.MaxValue: to its end.</param>
        static string? DigestOf(Func<string, int, int, string?> digest, string path, int from, int to) =>
            digest(path, from, to) is { Length: > 0 } has ? $"{path}{(from <= 1 && to == int.MaxValue ? "" : $" (lines {from}-{(to == int.MaxValue ? "" : to.ToString(CultureInfo.InvariantCulture))})")} has: {has}" : null;

        static int Number(Match match, string group) => int.TryParse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : 1;

        /// <summary>What a pruned read still says of its file, or null.</summary>
        internal static string? DigestIn(string? content) => content is not null && DigestLine.Match(content) is { Success: true } has ? content.Substring(has.Index).TrimEnd() : null;

        /// <summary>The files read last, with the place of their last read, whether its text is still there or not.</summary>
        static Dictionary<string, int> LastReads(IReadOnlyList<ChatMessage> history)
        {
            var last = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = history.Count - 1; i >= 0 && last.Count < MaxDigests; i--)
            {
                var m = history[i];
                if (m.Role != Roles.Tool || m.Content is null || m.ToolName is null || ToolRegistry.CanonicalName(m.ToolName) != "read") continue;
                var read = m.Pruned ? DigestLine.Match(m.Content) : ReadIn(m.Content);
                if (read.Success && !last.ContainsKey(read.Groups["path"].Value)) last[read.Groups["path"].Value] = i;
            }

            return last;
        }

        /// <summary>For a summary of the first <paramref name="end"/> messages: what the files read in them have, the last ones first, but not those the rest still shows. Null when there are none.</summary>
        internal static string? FilesRead(IReadOnlyList<ChatMessage> history, int end, Func<string, int, int, string?> digest)
        {
            const int MaxFiles = 4;
            var shown = FilesShown(history.Skip(end).ToList());
            var lines = new List<string>();
            for (int i = end - 1; i >= 0 && lines.Count < MaxFiles; i--)
            {
                var m = history[i];
                var reads = m.Content is null ? Enumerable.Empty<Match>()
                    : m.Role == Roles.User && m.Kind == MessageKind.Summary ? DigestLine.Matches(m.Content).Cast<Match>()
                    : m.Role != Roles.Tool || m.ToolName is null || ToolRegistry.CanonicalName(m.ToolName) != "read" ? Enumerable.Empty<Match>()
                    : new[] { m.Pruned ? DigestLine.Match(m.Content) : ReadIn(m.Content) };
                foreach (var read in reads.Where(r => r.Success))
                {
                    if (lines.Count == MaxFiles || !shown.Add(read.Groups["path"].Value)) continue;
                    bool whole = read.Groups["to"].Value == read.Groups["all"].Value;
                    if (DigestOf(digest, read.Groups["path"].Value, Number(read, "from"), whole ? int.MaxValue : Number(read, "to")) is { } has) lines.Add("- " + has);
                }
            }

            return lines.Count == 0 ? null : string.Join("\n", lines);
        }

        /// <summary>A window in which a few files read at once push out all that was read before.</summary>
        internal static bool IsTight(int budget) => budget < FollowedTokens;

        /// <summary>The share of the budget from which on old tool output goes, and the share that may stay then.</summary>
        internal static (double Threshold, double Keep) Shares(NexaConfig config, int budget)
        {
            if (config.Agent.PruneThreshold is null && IsTight(budget)) return (0.85, 0.75);
            return (config.Agent.PruneThreshold ?? ModelProfile.For(config).PruneThreshold, 0.5);
        }

        public static string OutdatedMarker(string path) => $"[outdated: {path} was edited after this read; read it again if you need it]";

        // The first line of a read result, and of the result of a tool that changed a file.
        static readonly Regex ReadHeader = new(@"^(?<path>.+?) \(lines (?<from>\d{1,9})-(?<to>\d{1,9}) of (?<all>\d+)\)", RegexOptions.CultureInvariant);
        static readonly Regex ChangeHeader = new(@"^(?:Edited|Created) (?<path>.+?) \([+\d]", RegexOptions.CultureInvariant);
        static readonly HashSet<string> ChangeTools = new(StringComparer.Ordinal) { "edit", "write", "replace_symbol" };

        /// <summary>The first line of a read in the conversation, also of one of which only the beginning is still there.</summary>
        static Match ReadIn(string content) => ReadHeader.Match(content.StartsWith(CutMarker, StringComparison.Ordinal) ? content.Substring(CutMarker.Length) : content);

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
                else if (tool == "read" && i < end && ReadIn(m.Content) is { Success: true } read)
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
        /// below <paramref name="limit"/>. Returns the estimated tokens freed. The notes of the request in progress are user
        /// messages, too: what belongs to it, and the request itself, stays.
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
                if (session.Turns > 0 && history.Take(nextUser).Any(m => m.Turn >= session.Turns)) break;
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
