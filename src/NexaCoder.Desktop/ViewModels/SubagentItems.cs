using System;
using System.Threading;
using System.Windows.Input;
using NexaCoder.Core.Agent.Subagents;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>
    /// The question where a piece of work is to be done: in this conversation or by a subagent. The agent waits for the answer;
    /// once there is one it shrinks to a line.
    /// </summary>
    public sealed class WorkPlaceItem : ChatItem
    {
        readonly Action<SubagentChoice> _answer;
        string _result = "";
        bool _isPending = true;

        public WorkPlaceItem(SubagentOffer offer, Action<SubagentChoice> answer)
        {
            _answer = answer;
            Offer = offer;
            SubagentCommand = Answer(true, false);
            HereCommand = Answer(false, false);
            AlwaysSubagentCommand = Answer(true, true);
            AlwaysHereCommand = Answer(false, true);
        }

        RelayCommand Answer(bool subagent, bool always) => new(() => Choose(new SubagentChoice(subagent, always)), () => IsPending);

        public SubagentOffer Offer { get; }

        public string Reason => Offer.Reason;

        /// <summary>What would be handed over; the user's own request stands just above, so it is not repeated.</summary>
        public string Task => Offer.ByModel ? Offer.Task : "";

        public ICommand SubagentCommand { get; }
        public ICommand HereCommand { get; }
        public ICommand AlwaysSubagentCommand { get; }
        public ICommand AlwaysHereCommand { get; }

        public bool IsPending
        {
            get => _isPending;
            private set
            {
                if (!Set(ref _isPending, value)) return;
                OnPropertyChanged(nameof(ResultText));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public string ResultText => _result;

        public void Choose(SubagentChoice choice)
        {
            if (!IsPending) return;
            _result = (choice.Subagent ? "✓ In a subagent" : "✓ In this conversation") + (choice.Always ? ", always (/permissions forgets it)" : "");
            IsPending = false;
            _answer(choice);
        }

        public void Expire()
        {
            if (!IsPending) return;
            _result = "– Not answered: where the work is to be done";
            IsPending = false;
        }
    }

    /// <summary>
    /// A subagent for the sidebar and for the view of its conversation. Its run changes on the agent's threads;
    /// <see cref="Refresh"/> is called on the UI thread.
    /// </summary>
    public sealed class SubagentEntry : ObservableObject
    {
        readonly Action<SubagentEntry> _open;
        int _scheduled;
        bool _isShown;
        int _ended;

        public SubagentEntry(SubagentRun run, ChatFeed feed, UiObserver observer, Action<SubagentEntry> open, Action<Action> post)
        {
            Run = run;
            Feed = feed;
            Observer = observer;
            _open = open;
            OpenCommand = new RelayCommand(() => _open(this));
            StopCommand = new RelayCommand(Stop, () => Run.IsRunning);

            // A fast model calls many tools: what is waiting to be shown is shown once.
            run.Changed += () =>
            {
                if (Interlocked.Exchange(ref _scheduled, 1) != 0) return;
                post(() =>
                {
                    Volatile.Write(ref _scheduled, 0);
                    Refresh();
                });
            };
        }

        public SubagentRun Run { get; }

        /// <summary>Its own conversation, live while it works.</summary>
        public ChatFeed Feed { get; }

        internal UiObserver Observer { get; }

        public ICommand OpenCommand { get; }
        public ICommand StopCommand { get; }

        public SubagentState State => Run.State;
        public bool IsRunning => Run.IsRunning;

        /// <summary>Its conversation is on the screen.</summary>
        public bool IsShown
        {
            get => _isShown;
            set => Set(ref _isShown, value);
        }

        /// <summary>"explore 2".</summary>
        public string Name => $"{Run.Kind.Name} {Run.Number}";

        public string Task => Run.Task;

        public string TaskLine => Run.Task.Replace("\r", "").Replace('\n', ' ');

        public string StateText => Run.State switch
        {
            SubagentState.Running => "working",
            SubagentState.Done => "done",
            SubagentState.Unfinished => "not finished",
            SubagentState.Stopped => "stopped",
            _ => "failed",
        };

        /// <summary>"working · 1m 20s · 4 steps".</summary>
        public string Status => $"{StateText} · {Time} · {Run.Steps} step{(Run.Steps == 1 ? "" : "s")}";

        /// <summary>For the sidebar: while it works, the line below says what it does.</summary>
        public string ShortStatus => IsRunning ? Status.Substring(StateText.Length + 3) : Status;

        /// <summary>With the tokens, where there is room for them.</summary>
        public string FullStatus => Status + (Run.Tokens > 0 ? $" · {Run.Tokens:N0} tokens" : "");

        /// <summary>The call it is at, or why its report may not be complete; empty when there is nothing to say.</summary>
        public string Detail => Run.IsRunning ? (Run.Now.Length > 0 ? Run.Now : "thinking...") : Run.Problem ?? "";

        public string Tooltip => $"{Run.Task}\n{FullStatus}{(Run.IsRunning || Run.Problem is null ? "" : "\n" + Run.Problem)}\nClick to see its conversation.";

        string Time
        {
            get
            {
                var time = Run.Elapsed;
                return time.TotalSeconds < 60 ? $"{(int)time.TotalSeconds}s" : $"{(int)time.TotalMinutes}m {time.Seconds}s";
            }
        }

        void Stop()
        {
            Run.Stop();
            Refresh();
        }

        public void Refresh()
        {
            // Its conversation ends with how it went, each time it was asked something.
            if (!Run.IsRunning && _ended != Run.Ended)
            {
                _ended = Run.Ended;
                Observer.Flush();
                Feed.EndRun();
                if (Run.State == SubagentState.Failed && Run.Report.Length > 0) Feed.AddNotice(Run.Report, NoticeLevel.Error);
                Feed.AddFooter(false, FullStatus + (Run.Problem is { } problem ? " · " + problem : ""), Run.State != SubagentState.Done);
            }

            foreach (var name in new[] { nameof(State), nameof(IsRunning), nameof(StateText), nameof(Status), nameof(ShortStatus), nameof(FullStatus), nameof(Detail), nameof(Tooltip) }) OnPropertyChanged(name);
            Changed?.Invoke();
        }

        /// <summary>Raised on the UI thread with each refresh.</summary>
        public event Action? Changed;
    }
}
