using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NexaCoder.Core.Files;
using NexaCoder.Core.Files.Sqlite;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>A file that /undo or /redo would put back.</summary>
    public sealed class FileRestore
    {
        public FileRestore(string target, string? source, bool changedSince)
        {
            Target = target;
            Source = source;
            ChangedSince = changedSince;
        }

        public string Target { get; }

        /// <summary>The copy to put back, or null to delete the file (it did not exist then).</summary>
        public string? Source { get; }

        /// <summary>Someone changed the file after NexaCoder last wrote it (or after the undo): those changes would be lost.</summary>
        public bool ChangedSince { get; }
    }

    /// <summary>What /undo or /redo would do; shown to the user before it happens.</summary>
    public sealed class UndoPlan
    {
        public UndoPlan(bool isRedo, int turn, string? request, IReadOnlyList<FileRestore> files, bool rewindsConversation, IReadOnlyList<string> commands)
        {
            IsRedo = isRedo;
            Turn = turn;
            Request = request;
            Files = files;
            RewindsConversation = rewindsConversation;
            Commands = commands;
        }

        public bool IsRedo { get; }

        /// <summary>It is about files that the user chose, with the changes of every request, and not about one request.</summary>
        public bool IsRevert { get; internal init; }

        /// <summary>Of a redo: what is put back.</summary>
        internal object? Undone { get; init; }

        /// <summary>The request (turn) concerned; 0 for changes from a session saved before turns were numbered.</summary>
        public int Turn { get; }

        /// <summary>The user's request in that turn, when it is still known.</summary>
        public string? Request { get; }

        public IReadOnlyList<FileRestore> Files { get; }

        /// <summary>True when the turn's messages are taken out of (or put back into) the conversation.</summary>
        public bool RewindsConversation { get; }

        /// <summary>Commands the turn ran with run_command: their effects are not undone.</summary>
        public IReadOnlyList<string> Commands { get; }

        public bool HasConflicts => Files.Any(f => f.ChangedSince);
    }

    public sealed class UndoOutcome
    {
        public UndoOutcome(IReadOnlyList<string> changed, IReadOnlyList<string> failed)
        {
            Changed = changed;
            Failed = failed;
        }

        /// <summary>Files restored or deleted.</summary>
        public IReadOnlyList<string> Changed { get; }

        /// <summary>"path: reason" for files that could not be put back; they stay undoable.</summary>
        public IReadOnlyList<string> Failed { get; }

        /// <summary>For <see cref="UndoManager.PlanRedo"/>, to put back just this; null when nothing was undone.</summary>
        public object? Undone { get; internal init; }
    }

    /// <summary>A file changed in this session, compared with before NexaCoder first changed it.</summary>
    public sealed class ChangedFile
    {
        public ChangedFile(string target, string? original, IReadOnlyList<int> turns)
        {
            Target = target;
            Original = original;
            Turns = turns;
        }

        public string Target { get; }

        /// <summary>The copy from before the first change, or null when NexaCoder created the file.</summary>
        public string? Original { get; }

        public IReadOnlyList<int> Turns { get; }

        public bool Exists => File.Exists(Target);

        /// <summary>The files changed since the session began, or by one request, in the order they were first changed.</summary>
        public static IReadOnlyList<ChangedFile> In(BackupStore backups, int? turn = null) => Of(backups.Changes.Where(c => turn is null || c.Turn == turn));

        /// <summary>The files changed by the requests from <paramref name="turn"/> on, compared with before them.</summary>
        public static IReadOnlyList<ChangedFile> Since(BackupStore backups, int turn) => Of(backups.Changes.Where(c => c.Turn >= turn));

        static IReadOnlyList<ChangedFile> Of(IEnumerable<FileChange> changes) =>
            changes
                .GroupBy(c => c.Target, PathUtil.Comparer)
                .Select(g => new ChangedFile(g.First().Target, g.First().Backup, g.Select(c => c.Turn).Distinct().ToList()))
                .ToList();

        /// <summary>The lines that changed; of a SQLite database the rows and tables.</summary>
        public DiffResult Diff(string display, int maxLines = 400)
        {
            if (SqliteFile.IsDatabase(Target) || (Original is not null && SqliteFile.IsDatabase(Original))) return SqliteDiff.Files(Original, Target, display, maxLines).Diff;
            var before = Original is null ? "" : TextFile.Read(Original).Text;
            var now = Exists ? TextFile.Read(Target).Text : "";
            return LineDiff.Unified(before, now, display, context: 3, maxLines: maxLines);
        }
    }

    /// <summary>
    /// Takes back a whole request at a time: the files it changed (from the copies <see cref="BackupStore"/> made)
    /// and, when it was not summarized away, its messages, so the model does not remember changes that are gone.
    /// Or single files, with the changes of every request, while the conversation stays. /redo puts either back. Effects of
    /// run_command are not tracked and are only reported.
    /// </summary>
    public sealed class UndoManager
    {
        sealed class UndoneTurn
        {
            public int Turn;
            public bool IsRevert;
            public string? Request;
            public IReadOnlyList<string> Commands = Array.Empty<string>();
            public IReadOnlyList<FileChange> Changes = Array.Empty<FileChange>();

            /// <summary>Each file as it was before the undo (Copy null: it did not exist), and its hash after the undo.</summary>
            public readonly List<(string Target, string? Copy, string? HashAfterUndo)> Files = new();

            public List<ChatMessage>? Messages;
            public int MessagesAt;
            public ChatMessage? Note;
            public int HistoryCountAfter;
        }

        readonly AgentSession _session;
        readonly ToolContext _context;
        readonly Action<ChatMessage> _append;
        readonly List<UndoneTurn> _redo = new();
        readonly Dictionary<int, string?> _undoneRequests = new();

        public UndoManager(AgentSession session, ToolContext context, Action<ChatMessage>? append = null)
        {
            _session = session;
            _context = context;
            _append = append ?? session.History.Add;
        }

        /// <summary>Told the number of a request that was undone (false) or put back (true).</summary>
        internal Action<int, bool>? Moved { get; set; }

        public bool CanRedo => _redo.Count > 0;

        /// <summary>A new request makes the undone ones impossible to put back.</summary>
        public void ClearRedo() => _redo.Clear();

        /// <summary>The newest request that can be undone, or null when there is none.</summary>
        public UndoPlan? PlanUndo()
        {
            var history = _session.History;
            int turn = -1;
            foreach (var c in _context.Backups.Changes) turn = Math.Max(turn, c.Turn);
            foreach (var m in history)
            {
                if (m.Role == Roles.User && m.Kind == MessageKind.Normal && m.Turn > 0) turn = Math.Max(turn, m.Turn);
            }

            if (turn < 0) return null;

            var files = Before(_context.Backups.Changes.Where(c => c.Turn == turn));
            bool rewinds = CanRewind(turn);
            if (files.Count == 0 && !rewinds) return null;

            return new UndoPlan(false, turn, RequestOf(turn), files, rewinds, Commands(turn));
        }

        /// <summary>Each file as it was before the first of these changes to it.</summary>
        static List<FileRestore> Before(IEnumerable<FileChange> changes) =>
            changes.GroupBy(c => c.Target, PathUtil.Comparer).Select(group =>
            {
                var first = group.First();
                var last = group.Last();
                return new FileRestore(first.Target, first.Backup, last.AfterHash is not null && BackupStore.Differs(first.Target, last.AfterHash));
            }).ToList();

        /// <summary>
        /// Single files back to before NexaCoder first changed them, whichever requests did; the conversation and the other files
        /// stay. Null when none of these has a change to take back.
        /// </summary>
        public UndoPlan? PlanRevert(IEnumerable<string> targets)
        {
            var chosen = new HashSet<string>(targets, PathUtil.Comparer);
            var files = Before(_context.Backups.Changes.Where(c => chosen.Contains(c.Target)));
            return files.Count == 0 ? null : new UndoPlan(false, 0, null, files, false, Array.Empty<string>()) { IsRevert = true };
        }

        /// <summary>The changed files whose path contains <paramref name="name"/>; only the one with exactly this path when there is one.</summary>
        public IReadOnlyList<ChangedFile> Matching(string name)
        {
            var wanted = PathUtil.ToSlash(name.Trim());
            var files = ChangedFiles().Select(f => (File: f, Path: PathUtil.ToSlash(_context.Display(f.Target)))).ToList();
            var exact = files.Where(f => f.Path.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            return (exact.Count > 0 ? exact : files.Where(f => f.Path.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)).Select(f => f.File).ToList();
        }

        /// <summary>Does what a plan of <see cref="PlanUndo"/> or <see cref="PlanRevert"/> says.</summary>
        public UndoOutcome Undo(UndoPlan plan)
        {
            if (plan.IsRedo) throw new ArgumentException("This is a redo plan.", nameof(plan));
            var backups = _context.Backups;
            var record = new UndoneTurn { Turn = plan.Turn, IsRevert = plan.IsRevert, Request = plan.Request, Commands = plan.Commands };
            if (!plan.IsRevert) _undoneRequests[plan.Turn] = plan.Request;
            var changed = new List<string>();
            var failed = new List<string>();
            var failedTargets = new HashSet<string>(PathUtil.Comparer);

            foreach (var file in plan.Files)
            {
                try
                {
                    var copy = File.Exists(file.Target) ? backups.Copy(file.Target, "redo_" + Path.GetFileName(file.Target)) : null;
                    BackupStore.PutBack(file.Target, file.Source);
                    record.Files.Add((file.Target, copy, BackupStore.Hash(file.Target)));
                    changed.Add(file.Target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed.Add($"{_context.Display(file.Target)}: {ex.Message}");
                    failedTargets.Add(file.Target);
                }

                backups.Touched(file.Target);
                _context.Tracker.Forget(file.Target);
            }

            // Files that could not be put back stay undoable.
            var removed = plan.IsRevert ? backups.RemoveFiles(new HashSet<string>(plan.Files.Select(f => f.Target), PathUtil.Comparer)) : backups.RemoveTurn(plan.Turn);
            backups.Restore(removed.Where(c => failedTargets.Contains(c.Target)));
            record.Changes = removed.Where(c => !failedTargets.Contains(c.Target)).ToList();

            var history = _session.History;
            int start = plan.RewindsConversation ? history.FindIndex(m => m.Turn == plan.Turn) : -1;
            if (start >= 0)
            {
                // Notes queued for the next request (Turn above this one) stay.
                record.Messages = new List<ChatMessage>();
                record.MessagesAt = start;
                for (int i = start; i < history.Count;)
                {
                    if (history[i].Turn > plan.Turn)
                    {
                        i++;
                        continue;
                    }

                    record.Messages.Add(history[i]);
                    history.RemoveAt(i);
                }

                _session.CurrentRequest = history.LastOrDefault(m => m.Role == Roles.User && m.Kind == MessageKind.Normal)?.Content;
            }
            else if (changed.Count > 0)
            {
                var what = Describe(plan.Files.Where(f => changed.Contains(f.Target)));
                record.Note = Note(plan.IsRevert
                    ? $"The user took back your changes to single files: {what}. Your other changes are still there. Read these files again before editing them, and do not make the same changes again unless the user asks for them."
                    : $"The user undid the file changes of an earlier request: {what}. Read files again before editing them.");
            }

            record.HistoryCountAfter = history.Count;
            bool keep = !plan.IsRevert || changed.Count > 0;
            if (keep) _redo.Add(record);
            if (!plan.IsRevert) Moved?.Invoke(plan.Turn, false);
            return new UndoOutcome(changed, failed) { Undone = keep ? record : null };
        }

        /// <summary>
        /// What was undone most recently, or null when there is nothing to redo. With <paramref name="undone"/> (see
        /// <see cref="UndoOutcome.Undone"/>) just that: null when it was put back already, a new request came, or it must wait
        /// for something newer.
        /// </summary>
        public UndoPlan? PlanRedo(object? undone = null)
        {
            if (_redo.Count == 0) return null;
            int at = undone is null ? _redo.Count - 1 : _redo.FindIndex(u => ReferenceEquals(u, undone));
            if (at < 0) return null;
            var r = _redo[at];
            if (at < _redo.Count - 1)
            {
                // Single files do not wait for what was undone after them, unless that is about the same files.
                var targets = new HashSet<string>(r.Files.Select(f => f.Target), PathUtil.Comparer);
                if (!r.IsRevert || _redo.Skip(at + 1).Any(u => u.Files.Any(f => targets.Contains(f.Target)))) return null;
            }

            var files = r.Files.Select(f => new FileRestore(f.Target, f.Copy, BackupStore.Differs(f.Target, f.HashAfterUndo))).ToList();
            bool rewinds = r.Messages is not null && _session.History.Count == r.HistoryCountAfter;
            return new UndoPlan(true, r.Turn, r.Request, files, rewinds, r.Commands) { IsRevert = r.IsRevert, Undone = r };
        }

        public UndoOutcome Redo(UndoPlan plan)
        {
            if (!plan.IsRedo) throw new ArgumentException("This is an undo plan.", nameof(plan));
            var r = plan.Undone as UndoneTurn;
            if (r is null || !_redo.Remove(r)) throw new ArgumentException("This was put back already.", nameof(plan));
            var changed = new List<string>();
            var failed = new List<string>();
            foreach (var (target, copy, _) in r.Files)
            {
                try
                {
                    BackupStore.PutBack(target, copy);
                    changed.Add(target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed.Add($"{_context.Display(target)}: {ex.Message}");
                }

                _context.Backups.Touched(target);
                _context.Tracker.Forget(target);
            }

            _context.Backups.Restore(r.Changes);
            if (!r.IsRevert) Moved?.Invoke(r.Turn, true);

            var history = _session.History;
            bool untouched = history.Count == r.HistoryCountAfter;
            if (r.Note is not null && untouched && history.Count > 0 && ReferenceEquals(history[history.Count - 1], r.Note))
            {
                history.RemoveAt(history.Count - 1);
            }
            else if (r.Messages is not null && untouched)
            {
                history.InsertRange(Math.Min(r.MessagesAt, history.Count), r.Messages);
                _session.CurrentRequest = r.Request ?? _session.CurrentRequest;
            }
            else if (changed.Count > 0)
            {
                Note("The user re-applied file changes that had been undone: " + string.Join(", ", changed.Select(_context.Display)) +
                     ". Read files again before editing them.");
            }

            return new UndoOutcome(changed, failed);
        }

        /// <summary>The user's request in a turn, when it is still known.</summary>
        public string? RequestOf(int turn)
        {
            if (turn <= 0) return null;
            var inHistory = _session.History.FirstOrDefault(m => m.Turn == turn && m.Role == Roles.User && m.Kind == MessageKind.Normal)?.Content;
            if (inHistory is not null) return inHistory;
            if (_undoneRequests.TryGetValue(turn, out var undone)) return undone; // partly undone: its messages are gone
            return turn == _session.Turns ? _session.CurrentRequest : null;
        }

        /// <summary>Files changed by the requests that can still be undone, in the order they were first changed.</summary>
        public IReadOnlyList<ChangedFile> ChangedFiles() => ChangedFile.In(_context.Backups);

        /// <summary>The files one request changed, compared with before that request.</summary>
        public IReadOnlyList<ChangedFile> ChangedFiles(int turn) => ChangedFile.In(_context.Backups, turn);

        /// <summary>Files that someone changed after the last of the requests from <paramref name="turn"/> on: undoing them loses that.</summary>
        public IReadOnlyList<string> ConflictsSince(int turn) =>
            _context.Backups.Changes.Where(c => c.Turn >= turn).GroupBy(c => c.Target, PathUtil.Comparer).Select(g => g.Last())
                .Where(c => c.AfterHash is not null && BackupStore.Differs(c.Target, c.AfterHash)).Select(c => c.Target).ToList();

        /// <summary>Takes back every request from <paramref name="turn"/> on, newest first; /redo puts them back one by one.</summary>
        public UndoOutcome UndoSince(int turn)
        {
            var changed = new List<string>();
            var failed = new List<string>();
            int last = int.MaxValue;
            while (PlanUndo() is { } plan && plan.Turn >= turn && plan.Turn < last)
            {
                last = plan.Turn;
                var outcome = Undo(plan);
                changed.AddRange(outcome.Changed);
                failed.AddRange(outcome.Failed);

                // An older version of that file must not be put under the newer one that could not be replaced.
                if (outcome.Failed.Count > 0) break;
            }

            return new UndoOutcome(changed.Distinct(PathUtil.Comparer).ToList(), failed);
        }

        bool CanRewind(int turn)
        {
            if (turn <= 0) return false;
            var history = _session.History;
            if (!history.Any(m => m.Turn == turn)) return false;
            return !history.Any(m => m.Kind == MessageKind.Summary && m.Turn >= turn);
        }

        IReadOnlyList<string> Commands(int turn)
        {
            var commands = new List<string>();
            foreach (var m in _session.History)
            {
                if (m.Turn != turn || m.ToolCalls is null) continue;
                foreach (var call in m.ToolCalls)
                {
                    if (ToolRegistry.CanonicalName(call.Name) != "run_command") continue;
                    string command;
                    try
                    {
                        command = CodingAgent.ParseArguments(call.Arguments)["command"]?.ToString() ?? call.Arguments;
                    }
                    catch (JsonException)
                    {
                        command = call.Arguments;
                    }

                    commands.Add(command.Trim());
                }
            }

            return commands;
        }

        ChatMessage Note(string text)
        {
            var note = ChatMessage.User("[note] " + text, MessageKind.Note);
            note.Turn = _session.Turns + 1;
            _append(note);
            return note;
        }

        string Describe(IEnumerable<FileRestore> files) =>
            string.Join(", ", files.Select(f => f.Source is null
                ? $"deleted {_context.Display(f.Target)} (you had created it)"
                : $"restored {_context.Display(f.Target)}"));
    }
}
