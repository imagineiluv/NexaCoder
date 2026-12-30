using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Desktop.Text;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Desktop.ViewModels
{
    // The subagents of the session: the list in the sidebar, the view of one's conversation, and /agent.
    public sealed partial class MainViewModel
    {
        SubagentEntry? _shownSubagent;

        /// <summary>The newest one first.</summary>
        public ObservableCollection<SubagentEntry> Subagents { get; } = new();

        /// <summary>The subagent whose conversation is shown in place of the main one; null shows the main one.</summary>
        public SubagentEntry? ShownSubagent
        {
            get => _shownSubagent;
            private set
            {
                var before = _shownSubagent;
                if (!Set(ref _shownSubagent, value)) return;
                if (before is not null) before.IsShown = false;
                if (value is not null)
                {
                    value.IsShown = true;
                    ShowInSubagent(Feed.PendingPermission);
                    ShowInSubagent(Feed.PendingChoice);
                }

                foreach (var name in new[] { nameof(ShownFeed), nameof(IsHome), nameof(PromptPlaceholder), nameof(EscapeText), nameof(HasRunningSubagent) }) OnPropertyChanged(name);
            }
        }

        /// <summary>The conversation on the screen.</summary>
        public ChatFeed ShownFeed => _shownSubagent?.Feed ?? Feed;

        public ICommand CloseSubagentCommand => new RelayCommand(CloseSubagent);

        /// <summary>What esc does while the agent works.</summary>
        public string EscapeText => _shownSubagent is null ? "  esc stop" : "  esc back";

        /// <summary>The one that works now, for the line over the prompt; the newest when there are several.</summary>
        public SubagentEntry? RunningSubagent => Subagents.FirstOrDefault(s => s.IsRunning);

        /// <summary>The line over the prompt shows while a subagent works, unless its conversation is on the screen.</summary>
        public bool HasRunningSubagent => _shownSubagent is null && RunningSubagent is not null;

        public string RunningSubagentText
        {
            get
            {
                if (RunningSubagent is not { } running) return "";
                int others = Subagents.Count(s => s.IsRunning) - 1;
                return $"{running.Status}  {OneLine(running.Detail, 100)}{(others > 0 ? $"  (+{others} more)" : "")}";
            }
        }

        public void OpenSubagent(SubagentEntry entry) => ShownSubagent = entry;

        public void CloseSubagent() => ShownSubagent = null;

        void ForgetSubagents()
        {
            CloseSubagent();
            Subagents.Clear();
            SubagentsChanged();
        }

        /// <summary>The list starts anew with each session. Subagents of an older one are only in its log files.</summary>
        void WatchSubagents(AppHost app)
        {
            ForgetSubagents();
            app.Subagents.Runs.Watch = run =>
            {
                // Called on the agent's thread. The feed is filled on the UI thread only.
                var feed = new ChatFeed { ExpandReasoning = Feed.ExpandReasoning, Root = Feed.Root };
                var observer = new UiObserver(feed, _post, () => _app?.Context);
                var entry = new SubagentEntry(run, feed, observer, OpenSubagent, _post);
                entry.Changed += SubagentsChanged;
                _post(() =>
                {
                    if (!ReferenceEquals(app, _app)) return;
                    feed.AddUser(run.Task, isPlan: false);
                    Subagents.Insert(0, entry);
                    while (Subagents.Count > SubagentRunsShown && Subagents.LastOrDefault(s => !s.IsRunning && !s.IsShown) is { } old) Subagents.Remove(old);
                    SubagentsChanged();
                });
                return observer;
            };
        }

        // Read again after a while: every key in "/agent plc" asks for them.
        static readonly TimeSpan AgentsMaxAge = TimeSpan.FromSeconds(3);
        IReadOnlyList<SubagentKind> _agents = Array.Empty<SubagentKind>();
        DateTime _agentsRead;

        IReadOnlyList<SubagentKind> OwnAgentsNow()
        {
            if (_app is null) return Array.Empty<SubagentKind>();
            if (DateTime.UtcNow - _agentsRead > AgentsMaxAge)
            {
                _agents = _app.Subagents.Own.All;
                _agentsRead = DateTime.UtcNow;
            }

            return _agents;
        }

        /// <summary>As many as the session keeps.</summary>
        const int SubagentRunsShown = 30;

        void SubagentsChanged()
        {
            if (_shownSubagent is not null) OnPropertyChanged(nameof(PromptPlaceholder));
            OnPropertyChanged(nameof(RunningSubagent));
            OnPropertyChanged(nameof(HasRunningSubagent));
            OnPropertyChanged(nameof(RunningSubagentText));
        }

        /// <summary>Every second while something runs: the times go on.</summary>
        void RefreshRunningSubagents()
        {
            foreach (var entry in Subagents.Where(s => s.IsRunning)) entry.Refresh();
        }

        /// <summary>A question waits in the main conversation: it is shown in the subagent's too, so it can be answered there.</summary>
        void ShowInSubagent(ChatItem? item)
        {
            if (item is null || _shownSubagent is not { } shown || shown.Feed.Items.Contains(item)) return;
            shown.Feed.EndStreaming();
            shown.Feed.Items.Add(item);
        }

        /// <summary>Runs <paramref name="work"/> as a request of the main conversation; true when it ran to its end.</summary>
        async Task<bool> RunSubagentAsync(string shown, Func<AppHost, CancellationToken, Task<DelegatedResult>> work)
        {
            var app = _app!;
            var isPlan = IsPlan;
            Feed.AddUser(shown, isPlan);
            var watch = Stopwatch.StartNew();
            var (done, cancelled, error) = await RunTaskAsync("Working", ct => work(app, ct));
            if (error is not null) Feed.AddNotice("Error: " + error.Message + ErrorHint(error), NoticeLevel.Error);
            if (done?.Run is { } run) AddSubagentFooter(run, done.Result.Steps, watch.Elapsed);
            else if (cancelled) Feed.AddFooter(isPlan, $"Subagent · stopped after {Seconds(watch.Elapsed)}", problem: true);
            RefreshAll();
            return done?.Run?.State is SubagentState.Done or SubagentState.Unfinished;
        }

        void AddSubagentFooter(SubagentRun run, int steps, TimeSpan elapsed) =>
            Feed.AddFooter(IsPlan, $"Subagent {run.Kind.Name} {run.Number} · {Seconds(elapsed)} · {steps} step{(steps == 1 ? "" : "s")}{(run.Problem is { } problem ? " · " + problem : "")}",
                run.State != SubagentState.Done);

        /// <summary>
        /// "/agent [explore|review|edit|name of an own one] what to do" starts one; "/agent 2" shows the conversation of the second one, and "/agent 2
        /// what else" asks it more. Alone it shows the newest.
        /// </summary>
        async Task RunAgentCommandAsync(string argument)
        {
            if (!Ready()) return;
            var own = _app!.Subagents.Own;
            var command = AgentCommand.Read(argument, _app.Subagents.Runs, own);
            if (command.LacksTask)
            {
                Feed.AddNotice(command.MissingTask(own), NoticeLevel.Warning);
                return;
            }

            if (command.Action == AgentAction.New)
            {
                try
                {
                    var path = own.Create(command.Text);
                    _agentsRead = default;
                    Feed.AddNotice(OwnAgents.Written(command.Text, path));
                    OpenInEditor(new FileLocation(path));
                }
                catch (InvalidOperationException ex)
                {
                    Feed.AddNotice(ex.Message, NoticeLevel.Warning);
                }

                return;
            }

            if (command.Action != AgentAction.Start)
            {
                var entry = command.Number is { } number ? Subagents.FirstOrDefault(s => s.Run.Number == number) : Subagents.FirstOrDefault();
                if (entry is null)
                {
                    Feed.AddNotice((Subagents.Count == 0 ? "No subagent has worked in this session yet." : $"There is no subagent {command.Number} in this session.") + "\n" + AgentCommand.UsageWith(own));
                    return;
                }

                OpenSubagent(entry);
                if (command.Action == AgentAction.AskMore) await AskSubagentAsync(entry, command.Text, fromPrompt: false);
                return;
            }

            if (command.Kind.ChangesFiles && IsPlan)
            {
                Feed.AddNotice("The plan agent changes no files: switch to Build (tab) first.", NoticeLevel.Warning);
                return;
            }

            if (BusyGuard()) return;
            CloseSubagent();
            await RunWithQueueAsync(() => RunSubagentAsync(command.Text.Length > 0 ? command.Text : "Review the changes made in this session.",
                (app, ct) => app.Subagents.StartAsync(command.Kind, command.Text, _observer, ct)));
        }

        /// <summary>The prompt while a subagent's conversation is shown: a question for that subagent.</summary>
        async Task AskSubagentAsync(SubagentEntry entry, string question, bool fromPrompt)
        {
            var problem = entry.IsRunning ? "It still works on its task. Wait until it is done, or stop it first."
                : IsBusy ? BusyMessage
                : !entry.Run.CanAsk ? "This subagent cannot be asked anything more." : null;
            if (problem is not null)
            {
                entry.Feed.AddNotice(problem, NoticeLevel.Warning); // the question stays in the prompt
                return;
            }

            if (fromPrompt)
            {
                SetPrompt("");
                Remember(question);
            }

            entry.Feed.AddUser(question, isPlan: false);

            // The main conversation gets the question and the answer too: the agent there goes on from them.
            await RunWithQueueAsync(() => RunSubagentAsync(question, (app, ct) => app.Subagents.AskAsync(entry.Run, question, _observer, ct)));
        }
    }
}
