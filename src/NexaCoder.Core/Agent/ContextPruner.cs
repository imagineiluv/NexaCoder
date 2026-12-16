using System;
using System.Linq;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Keeps the prompt inside the context window. Pruning happens rarely and in one large batch, so the
    /// server's prompt cache (llama.cpp / vLLM prefix cache) stays valid between steps.
    /// </summary>
    public static class ContextPruner
    {
        public const string PrunedMarker = "[old tool output removed to save context; run the tool again if you need it]";

        public static int Budget(NexaConfig config, int fixedTokens) =>
            Math.Max(1024, config.Llm.ContextWindow - config.Llm.MaxOutputTokens - fixedTokens);

        /// <summary>Returns the number of estimated tokens freed (0 when nothing was done).</summary>
        public static int MaybePrune(AgentSession session, NexaConfig config, int fixedTokens, IAgentObserver observer, bool force = false)
        {
            var history = session.History;
            double scale = Compat.Clamp(session.EstimateScale, 0.5, 3.0);
            int budget = Budget(config, fixedTokens);
            var sizes = history.Select(m => (int)(TokenEstimator.Estimate(m) * scale)).ToList();
            int used = sizes.Sum();
            if (!force && used < budget * config.Agent.PruneThreshold) return 0;

            // When the server rejected the prompt, our budget is evidently too optimistic: aim for half of what we sent.
            int target = force ? Math.Min(budget / 2, used / 2) : budget / 2;
            int dropAbove = force ? target : (int)(budget * 0.9);
            int before = used;

            // Protect the most recent part of the conversation: about 30% of the budget and at least 4 messages,
            // or only the newest message when forced.
            int minProtected = force ? 1 : 4;
            int protectFrom = history.Count;
            int tail = 0;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                tail += sizes[i];
                if (history.Count - i > minProtected && (force || tail > budget * 0.3)) break;
                protectFrom = i;
            }

            // 1. Replace old tool output, oldest first.
            for (int i = 0; i < protectFrom && used > target; i++)
            {
                var m = history[i];
                if (m.Role != Roles.Tool || m.Pruned || (m.Content?.Length ?? 0) <= PrunedMarker.Length) continue;
                m.Content = PrunedMarker;
                m.Pruned = true;
                int size = (int)(TokenEstimator.Estimate(m) * scale);
                used -= sizes[i] - size;
                sizes[i] = size;
            }

            // 2. Shorten long old assistant text.
            for (int i = 0; i < protectFrom && used > target; i++)
            {
                var m = history[i];
                if (m.Role != Roles.Assistant || m.Content is null || m.Content.Length <= 1200) continue;
                m.Content = m.Content.Substring(0, 600) + "\n...[truncated to save context]";
                m.Reasoning = null;
                int size = (int)(TokenEstimator.Estimate(m) * scale);
                used -= sizes[i] - size;
                sizes[i] = size;
            }

            // 3. Drop whole old turns (user message up to the next user message), never the current one.
            while (used > dropAbove && history.Count > 1 && history[0].Role == Roles.User)
            {
                int nextUser = history.FindIndex(1, m => m.Role == Roles.User);
                if (nextUser < 0 || nextUser >= protectFrom) break;
                for (int i = 0; i < nextUser; i++) used -= sizes[i];
                history.RemoveRange(0, nextUser);
                sizes.RemoveRange(0, nextUser);
                protectFrom -= nextUser;
            }

            int freed = before - used;
            if (freed > 0) observer.OnNotice($"Context pruned: ~{freed:N0} tokens freed (~{used:N0} of {budget:N0} in use).");
            return freed;
        }
    }
}
