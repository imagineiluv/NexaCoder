using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>
    /// Receives the agent's events on its own threads and replays them, in order, on the UI thread through
    /// <c>post</c>. Streamed text is merged, so a fast model does not flood the UI with one update per token.
    /// Edits get a diff whether or not they needed approval: the file is read before and after the tool runs.
    /// </summary>
    public sealed class UiObserver : IAgentObserver, IToolProgressObserver, IApprovalPrompt, ISubagentChooser
    {
        readonly ChatFeed _feed;
        readonly Action<Action> _post;
        readonly Func<ToolContext?> _context;
        readonly ConcurrentQueue<object> _queue = new();
        readonly ConcurrentDictionary<string, EditSnapshot> _edits = new();
        int _scheduled;
        OrdinaryRunBudget? _ordinaryProgress;

        internal OrdinaryRunBudget? OrdinaryProgress
        {
            get => Volatile.Read(ref _ordinaryProgress);
            set => Volatile.Write(ref _ordinaryProgress, value);
        }

        void Phase(OrdinaryRunPhase phase)
        {
            var run = OrdinaryProgress;
            if (run is not null) run.Phase = phase;
        }

        public UiObserver(ChatFeed feed, Action<Action> post, Func<ToolContext?> context)
        {
            _feed = feed;
            _post = post;
            _context = context;
        }

        /// <summary>Raised on the UI thread when the server reports token use.</summary>
        public event Action<TokenUsage>? UsageReported;

        sealed class Delta
        {
            public Delta(bool reasoning, string text)
            {
                Reasoning = reasoning;
                Text = text;
            }

            public bool Reasoning { get; }
            public string Text { get; }
        }

        sealed class EditSnapshot
        {
            public EditSnapshot(string path, string display, string? before)
            {
                Path = path;
                Display = display;
                Before = before;
            }

            public string Path { get; }
            public string Display { get; }
            public string? Before { get; }
        }

        public void OnTextDelta(string text) { Phase(OrdinaryRunPhase.Answering); Enqueue(new Delta(false, text)); }

        public void OnReasoningDelta(string text) { Phase(OrdinaryRunPhase.Reasoning); Enqueue(new Delta(true, text)); }

        public void OnStepStart(int step) { Phase(OrdinaryRunPhase.WaitingForModel); Enqueue(new Action(() => _feed.EndStreaming())); }

        public void OnToolCall(ToolCall call, string summary)
        {
            Phase(OrdinaryRunPhase.Tool);
            // Runs before the tool does: remember the file an edit is about to change.
            if (IsEdit(call.Name) && Snapshot(call) is { } snapshot) _edits[call.Id] = snapshot;
            var context = _context();
            var location = context is null ? null : LocationOf(call, context);
            Enqueue(new Action(() => _feed.AddTool(call.Id, call.Name, summary, location)));
        }

        public void OnToolResult(ToolCall call, ToolResult result)
        {
            Phase(OrdinaryRunPhase.WaitingForModel);
            IReadOnlyList<DiffLine>? diff = null;
            if (_edits.TryRemove(call.Id, out var snapshot) && !result.IsError) diff = DiffAfter(snapshot);
            Enqueue(new Action(() => _feed.CompleteTool(call.Id, call.Name, result.Output, result.IsError, diff)));
        }

        public void OnToolProgress(ToolCall call, string message) => Enqueue(new Action(() => _feed.ReportTool(call.Id, message)));

        public void OnNotice(string message)
        {
            var level = message.StartsWith("LLM error", StringComparison.Ordinal) ? NoticeLevel.Error : NoticeLevel.Warning;
            Enqueue(new Action(() => _feed.AddNotice(message, level)));
        }

        public void OnUsage(TokenUsage usage) => Enqueue(new Action(() => UsageReported?.Invoke(usage)));

        public void OnAttachments(IReadOnlyList<AttachedFile> files) => Enqueue(new Action(() => _feed.SetAttachments(files)));

        public async Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Phase(OrdinaryRunPhase.Approval);
            try
            {
                return await AskAsync<ApprovalDecision>(answer =>
                {
                    var item = _feed.AddPermission(request, answer);
                    return () =>
                    {
                        if (request.AutoApprovalGranted.IsCancellationRequested) item.MarkAutomaticallyApproved();
                        else item.Expire();
                    };
                }, cancellationToken).ConfigureAwait(false);
            }
            finally { Phase(OrdinaryRunPhase.Tool); }
        }

        public async Task<SubagentChoice> ChooseAsync(SubagentOffer offer, CancellationToken cancellationToken)
        {
            Phase(OrdinaryRunPhase.Approval);
            try { return await AskAsync<SubagentChoice>(answer => _feed.AddChoice(offer, answer).Expire, cancellationToken).ConfigureAwait(false); }
            finally { Phase(OrdinaryRunPhase.WaitingForModel); }
        }

        /// <param name="show">Shows the question, whose answer goes to the action it gets; returns what takes the question back.</param>
        Task<T> AskAsync<T>(Func<Action<T>, Action> show, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action? expire = null;
            Enqueue(new Action(() =>
            {
                if (answer.Task.IsCompleted) return; // stopped before it was shown
                expire = show(given => answer.TrySetResult(given));
                if (answer.Task.IsCanceled) expire(); // cancellation can race the UI insertion
            }));

            if (cancellationToken.CanBeCanceled)
            {
                var registration = cancellationToken.Register(() =>
                {
                    if (answer.TrySetCanceled()) Enqueue(new Action(() => expire?.Invoke()));
                });
                answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
            }

            return answer.Task;
        }

        /// <summary>Applies everything queued so far now (on the UI thread), e.g. before writing the turn footer.</summary>
        public void Flush() => Drain();

        void Enqueue(object item)
        {
            _queue.Enqueue(item);
            if (Interlocked.Exchange(ref _scheduled, 1) == 0) _post(Drain);
        }

        void Drain()
        {
            Volatile.Write(ref _scheduled, 0);
            var text = new StringBuilder();
            bool reasoning = false;

            void FlushText()
            {
                if (text.Length == 0) return;
                if (reasoning) _feed.AppendReasoning(text.ToString());
                else _feed.AppendText(text.ToString());
                text.Clear();
            }

            while (_queue.TryDequeue(out var item))
            {
                if (item is Delta delta)
                {
                    if (text.Length > 0 && delta.Reasoning != reasoning) FlushText();
                    reasoning = delta.Reasoning;
                    text.Append(delta.Text);
                    continue;
                }

                FlushText();
                ((Action)item)();
            }

            FlushText();
        }

        // Models also use other names for these (edit_file, str_replace, write_file...): the registry maps them.
        static bool IsEdit(string toolName) => ToolRegistry.CanonicalName(toolName) is "edit" or "write" or "replace_symbol";

        EditSnapshot? Snapshot(ToolCall call)
        {
            var context = _context();
            if (context is null) return null;
            try
            {
                var path = new ToolArgs(CodingAgent.ParseArguments(call.Arguments)).GetString("path");
                if (string.IsNullOrWhiteSpace(path)) return null;
                var full = context.ResolvePath(path);
                var before = File.Exists(full) ? TextFile.Read(full).Text : null;
                return new EditSnapshot(full, context.Display(full), before);
            }
            catch (Exception)
            {
                // A bad path or an unreadable file: the tool reports it; the view just shows no diff.
                return null;
            }
        }

        /// <summary>
        /// The file a call reads or changes, as the view shows it, with the line a read starts at; null for the other tools.
        /// The open link of a tool row uses it.
        /// </summary>
        public static FileLocation? LocationOf(ToolCall call, ToolContext context)
        {
            if (ToolRegistry.CanonicalName(call.Name) is not ("read" or "outline" or "edit" or "write" or "replace_symbol")) return null;
            try
            {
                var args = new ToolArgs(CodingAgent.ParseArguments(call.Arguments));
                var path = args.GetString("path");
                if (string.IsNullOrWhiteSpace(path)) return null;
                return new FileLocation(context.Display(context.ResolvePath(path)), args.GetInt("offset") ?? 0);
            }
            catch (Exception)
            {
                // Arguments the tool will refuse: no link.
                return null;
            }
        }

        static IReadOnlyList<DiffLine>? DiffAfter(EditSnapshot snapshot)
        {
            try
            {
                if (!File.Exists(snapshot.Path)) return null;
                var after = TextFile.Read(snapshot.Path).Text;
                if (after == snapshot.Before) return null;
                return UnifiedDiff.Parse(LineDiff.Unified(snapshot.Before ?? "", after, snapshot.Display, context: 3, maxLines: 300).Text, snapshot.Display);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
