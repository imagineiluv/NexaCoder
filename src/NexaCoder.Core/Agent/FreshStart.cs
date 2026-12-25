using System.Collections.Generic;
using System.Linq;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Whether an attempt at a request is stuck for good, so that a new one from the beginning is worth more than going on (agent.freshStarts).
    /// An 8B model that has gone wrong does not find back: of 28 evaluation runs that were still going after 20 of 40 steps 4 passed, while the
    /// same tasks pass in 35 of 100 runs from the start. A pass takes 11 steps, and 18 or fewer in nine of ten. What the model has in its context by
    /// then is its own mistakes, and it copies from them; no wording gets it out of that, a new sample does.
    /// </summary>
    internal sealed class FreshStart
    {
        /// <summary>A second attempt needs about as many steps as one that passes.</summary>
        internal const int StepsNeeded = 12;

        /// <summary>
        /// After half of the steps, with so many signs that the model goes round in circles: 5 of 66 passed runs had as many in the end, and 19 of 28 stuck ones.
        /// A long piece of work that makes progress has none of them, however many steps it takes.
        /// </summary>
        internal const int Signs = 3;

        static readonly string[] Circles =
        {
            AgentStats.CallsRepeatBlocked, AgentStats.ReadAgain, AgentStats.SearchAgain, AgentStats.ChangeForced, AgentStats.EditUnchanged, AgentStats.EditNotFound, AgentStats.NudgeSteps,
        };

        readonly AgentStats _stats;
        readonly int _maxSteps;
        readonly int _before;

        public FreshStart(AgentStats stats, int maxSteps)
        {
            _stats = stats;
            _maxSteps = maxSteps;
            _before = Count();
        }

        /// <param name="blocked">The model repeats a call that was refused, and the request would be stopped for it.</param>
        public bool IsDue(int step, bool blocked) => _maxSteps - step >= StepsNeeded && (blocked || step * 2 >= _maxSteps && Count() - _before >= Signs);

        int Count() => Circles.Sum(name => _stats[name]);

        /// <summary>How many new attempts one request gets.</summary>
        public static int Allowed(NexaConfig config) =>
            Compat.Clamp(config.Agent.FreshStarts ?? (ModelProfile.For(config) == ModelProfile.Small ? 1 : 0), 0, 3);
    }

    /// <summary>The conversation as it was before a request, to begin that request again.</summary>
    internal sealed class Beginning
    {
        readonly List<ChatMessage> _history;
        readonly RouteState? _route;

        /// <param name="notes">Those that wait for the request, and go in front of it.</param>
        public Beginning(AgentSession session, IEnumerable<string> notes)
        {
            _history = session.History.Select(m => m.Copy()).ToList(); // the messages themselves are shortened when the context is full
            _route = session.LastRoute;
            Notes = notes.ToList();
        }

        public IReadOnlyList<string> Notes { get; }

        public void Restore(AgentSession session)
        {
            session.History.Clear();
            session.History.AddRange(_history.Select(m => m.Copy()));
            session.LastRoute = _route;
        }
    }
}
