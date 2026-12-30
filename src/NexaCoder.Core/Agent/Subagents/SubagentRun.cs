using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Subagents
{
    public enum SubagentState
    {
        Running,
        Done,

        /// <summary>It gave a report, but ran into a limit or did not look at any code.</summary>
        Unfinished,

        /// <summary>The user stopped it.</summary>
        Stopped,

        /// <summary>An error, or no report at all.</summary>
        Failed,
    }

    /// <summary>
    /// One subagent from its start on, for whoever watches it: what it was asked, what it does now and what it reported. It keeps
    /// its conversation, so it can be asked more once it is done. Its members are read from any thread.
    /// </summary>
    public sealed class SubagentRun
    {
        readonly object _gate = new();
        readonly Stopwatch _time = new();
        CancellationTokenSource? _running;

        internal SubagentRun(SubagentKind kind, string task, bool byUser)
        {
            Kind = kind;
            Task = task.Trim();
            Question = Task;
            ByUser = byUser;
        }

        /// <summary>1 for the first one of the session.</summary>
        public int Number { get; internal set; }

        public SubagentKind Kind { get; }

        /// <summary>What it was started for.</summary>
        public string Task { get; }

        /// <summary>What it works on now: its task, or what it was asked after that.</summary>
        public string Question { get; private set; }

        /// <summary>The user started it, not the model.</summary>
        public bool ByUser { get; }

        public SubagentState State { get; private set; } = SubagentState.Running;

        public bool IsRunning => State == SubagentState.Running;

        /// <summary>The time it worked, without the time between two questions.</summary>
        public TimeSpan Elapsed => _time.Elapsed;

        public int Steps { get; private set; }

        /// <summary>Everything it sent and received.</summary>
        public long Tokens { get; private set; }

        /// <summary>What it does now: "read src/A.cs"; empty while it thinks and when it is done.</summary>
        public string Now { get; private set; } = "";

        /// <summary>Its last report, or why there is none.</summary>
        public string Report { get; private set; } = "";

        /// <summary>Why the report may not be complete: "it reached its limit of 15 steps"; or null.</summary>
        public string? Problem { get; private set; }

        /// <summary>Whether it can be asked more: it still has its conversation. An architect answers in a form of its own.</summary>
        public bool CanAsk => Agent is not null && !IsRunning && Kind != SubagentKind.Architect;

        /// <summary>Raised, on any thread, when something above changed.</summary>
        public event Action? Changed;

        internal CodingAgent? Agent { get; set; }
        internal ToolContext? Context { get; set; }

        /// <summary>Who shows its conversation (<see cref="SubagentRuns.Watch"/>); null: nobody.</summary>
        internal IAgentObserver? Shown { get; set; }

        /// <summary>Real code went with the question, so an answer without a tool call is no guess.</summary>
        public bool HasSeenCode { get; internal set; }

        internal bool IsStopping { get; private set; }

        /// <summary>Stops only this subagent; the agent it works for goes on. Nothing happens when it is done.</summary>
        public void Stop()
        {
            lock (_gate)
            {
                if (_running is null || IsStopping) return;
                IsStopping = true;
                _running.Cancel();
            }

            Changed?.Invoke();
        }

        /// <summary>How often it came to an end: once for its task, and once for each question after it.</summary>
        public int Ended { get; private set; }

        internal void Begin(string question, CancellationTokenSource running)
        {
            lock (_gate)
            {
                _running = running;
                IsStopping = false;
                Question = question.Trim();
                State = SubagentState.Running;
                Problem = null;
                Now = "";
                _time.Start();
            }

            Changed?.Invoke();
        }

        internal void End(SubagentState state, string report, string? problem)
        {
            lock (_gate)
            {
                _running = null;
                _time.Stop();
                State = state;
                Report = report;
                Problem = problem;
                Now = "";
                Ended++;
            }

            Changed?.Invoke();
        }

        internal void Step()
        {
            Steps++;
            Now = "";
            Changed?.Invoke();
        }

        internal void Calls(string summary)
        {
            Now = summary;
            Changed?.Invoke();
        }

        internal void Uses(TokenUsage usage)
        {
            Tokens += usage.Total;
            Changed?.Invoke();
        }
    }

    /// <summary>The subagents of a session, the first one first.</summary>
    public sealed class SubagentRuns
    {
        /// <summary>More are not kept: each holds a conversation. The oldest ones that are done go first.</summary>
        internal const int Kept = 30;

        readonly object _gate = new();
        readonly List<SubagentRun> _all = new();
        int _last;

        public IReadOnlyList<SubagentRun> All
        {
            get
            {
                lock (_gate) return _all.ToArray();
            }
        }

        /// <summary>
        /// Called, on any thread, before a subagent starts: whoever shows its conversation returns the observer for it, null
        /// for none.
        /// </summary>
        public Func<SubagentRun, IAgentObserver?>? Watch { get; set; }

        public SubagentRun? Find(int number)
        {
            lock (_gate) return _all.Find(r => r.Number == number);
        }

        internal IAgentObserver? Add(SubagentRun run)
        {
            lock (_gate)
            {
                run.Number = ++_last;
                _all.Add(run);
                while (_all.Count > Kept && _all.FindIndex(r => !r.IsRunning) is >= 0 and var old) _all.RemoveAt(old);
            }

            return Watch?.Invoke(run);
        }
    }
}
