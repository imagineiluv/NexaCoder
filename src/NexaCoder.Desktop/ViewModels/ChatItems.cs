using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Input;
using System.Windows.Media;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.Controls;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>One entry of the conversation view; each subclass has its own look (MainWindow.xaml data templates).</summary>
    public abstract class ChatItem : ObservableObject
    {
    }

    public sealed class UserItem : ChatItem
    {
        public UserItem(string text, bool isPlan)
        {
            Text = text;
            IsPlan = isPlan;
        }

        public string Text { get; }

        /// <summary>Sent to the plan agent: the bar beside it takes the plan color.</summary>
        public bool IsPlan { get; }

        IReadOnlyList<AttachmentChip> _attachments = Array.Empty<AttachmentChip>();

        /// <summary>The files named with @: what was sent with the request, and what could not be.</summary>
        public IReadOnlyList<AttachmentChip> Attachments
        {
            get => _attachments;
            set
            {
                if (Set(ref _attachments, value)) OnPropertyChanged(nameof(HasAttachments));
            }
        }

        public bool HasAttachments => _attachments.Count > 0;
    }

    /// <summary>A file named with @ in a request, shown under it.</summary>
    public sealed class AttachmentChip
    {
        /// <param name="root">The repository, for showing a picture; null shows none.</param>
        public AttachmentChip(AttachedFile file, string? root = null)
        {
            Path = file.Path;
            Detail = file.Error ?? file.Summary ?? "";
            IsError = file.Error is not null;
            if (!IsError)
            {
                // "@src/A.cs:40-80": open at line 40.
                var range = new Mention(0, 0, file.Mention, false).Candidates().FirstOrDefault(c => c.FirstLine is not null);
                Location = new FileLocation(file.Path, range?.FirstLine ?? 0);
                IsPicture = root is not null && ImageFile.IsImage(file.Path);
                if (IsPicture) _picture = System.IO.Path.Combine(root!, file.Path);
            }
        }

        readonly string? _picture;

        /// <summary>A picture that was sent: it is shown under its name.</summary>
        public bool IsPicture { get; }

        /// <summary>The picture, made small; null when it cannot be read (any more). Read from a background thread.</summary>
        public ImageSource? Preview => _picture is null ? null : Thumbnail.Read(_picture, PreviewHeight);

        /// <summary>Twice what is shown, for screens with a high resolution.</summary>
        const int PreviewHeight = 360;

        public string Path { get; }

        /// <summary>The file (or folder) to open with a click; null when nothing was found.</summary>
        public FileLocation? Location { get; }

        /// <summary>"120 lines", or why it was not attached.</summary>
        public string Detail { get; }

        public bool IsError { get; }

        public string Tooltip => IsError ? "Not sent: " + Detail : "Sent with the request (" + Detail + "). Click to open it" + (IsPicture ? "." : " in the editor.");
    }

    /// <summary>The model's answer, rendered as markdown; it grows while it streams in.</summary>
    public sealed class AssistantItem : ChatItem
    {
        readonly StringBuilder _text = new();
        bool _isStreaming = true;

        public string Text => _text.ToString();

        public bool IsStreaming
        {
            get => _isStreaming;
            set => Set(ref _isStreaming, value);
        }

        public void Append(string text)
        {
            if (text.Length == 0) return;
            _text.Append(text);
            OnPropertyChanged(nameof(Text));
        }
    }

    public sealed class ReasoningItem : ChatItem
    {
        readonly StringBuilder _text = new();
        bool _isStreaming = true;
        bool _isExpanded;

        int _lines, _lineEnds; // counted as the text comes in: the header changes with every piece

        public ReasoningItem(bool expanded)
        {
            _isExpanded = expanded;
            ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        }

        public string Text => _text.ToString().Trim();

        public bool IsStreaming
        {
            get => _isStreaming;
            set
            {
                if (Set(ref _isStreaming, value)) OnPropertyChanged(nameof(Header));
            }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (Set(ref _isExpanded, value)) OnPropertyChanged(nameof(Header));
            }
        }

        public string Header
        {
            get
            {
                var state = IsStreaming ? "Thinking..." : "Thought";
                return IsExpanded || _lines == 0 ? state : $"{state} ({_lines} line{(_lines == 1 ? "" : "s")}, click to show)";
            }
        }

        public ICommand ToggleCommand { get; }

        public void Append(string text)
        {
            if (text.Length == 0) return;
            _text.Append(text);
            foreach (var c in text)
            {
                if (c == '\n')
                {
                    _lineEnds++;
                }
                else if (!char.IsWhiteSpace(c))
                {
                    // Empty lines before the first word and after the last one are not shown.
                    _lines += _lines == 0 ? 1 : _lineEnds;
                    _lineEnds = 0;
                }
            }

            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(Header));
        }
    }

    /// <summary>A tool call: one line while it runs, then its result (collapsed) and, for edits, the diff.</summary>
    public sealed class ToolItem : ChatItem
    {
        string _output = "";
        bool _isError;
        bool _isRunning = true;
        bool _isExpanded;
        IReadOnlyList<DiffLine> _diff = Array.Empty<DiffLine>();
        FileLocation? _location;

        public ToolItem(string id, string name, string summary, FileLocation? location = null)
        {
            Id = id;
            Name = name;
            Summary = summary;
            Icon = Glyphs.ForTool(name);
            _location = location;
            ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded, () => HasOutput);
        }

        public string Id { get; }
        public string Name { get; }
        public string Summary { get; }

        /// <summary>A character of the icon font (<see cref="Glyphs"/>).</summary>
        public string Icon { get; }

        public ICommand ToggleCommand { get; }

        /// <summary>The file the call read or changed (an edit: where the change starts), for the open link; null for other tools.</summary>
        public FileLocation? Location
        {
            get => _location;
            private set
            {
                if (Set(ref _location, value)) OnPropertyChanged(nameof(HasLocation));
            }
        }

        public bool HasLocation => _location is not null;

        public string Output
        {
            get => _output;
            private set
            {
                if (Set(ref _output, value))
                {
                    OnPropertyChanged(nameof(HasOutput));
                    OnPropertyChanged(nameof(ResultHint));
                    OnPropertyChanged(nameof(HasHint));
                }
            }
        }

        public bool HasOutput => _output.Length > 0;

        public bool IsError
        {
            get => _isError;
            private set => Set(ref _isError, value);
        }

        public bool IsRunning
        {
            get => _isRunning;
            private set => Set(ref _isRunning, value);
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (Set(ref _isExpanded, value)) OnPropertyChanged(nameof(ResultHint));
            }
        }

        public IReadOnlyList<DiffLine> Diff
        {
            get => _diff;
            private set
            {
                if (Set(ref _diff, value)) OnPropertyChanged(nameof(HasDiff));
            }
        }

        public bool HasDiff => _diff.Count > 0;

        /// <summary>What a running call that takes long (a subagent) does now: "[subagent explore] read src/A.cs".</summary>
        public string Progress { get; private set; } = "";

        public void Report(string message)
        {
            Progress = message;
            OnPropertyChanged(nameof(Progress));
            OnPropertyChanged(nameof(ResultHint));
            OnPropertyChanged(nameof(HasHint));
        }

        public bool HasHint => ResultHint.Length > 0;

        /// <summary>The first line of the result and how much more there is: "Edited A.cs (+3 -1 lines). (+12 lines)".</summary>
        public string ResultHint
        {
            get
            {
                if (_output.Length == 0) return IsRunning ? Progress : "";
                var lines = _output.TrimEnd('\n').Split('\n');
                var first = lines[0].Trim();
                if (first.Length > 140) first = first.Substring(0, 137) + "...";
                if (IsExpanded) return first + "  (click to hide)";
                return lines.Length > 1 ? $"{first}  (+{lines.Length - 1} lines)" : first;
            }
        }

        public void Complete(string output, bool isError, IReadOnlyList<DiffLine>? diff)
        {
            Output = output.TrimEnd();
            IsError = isError;
            if (diff is not null)
            {
                Diff = diff;
                if (FileLocation.FirstChange(diff) is { } change) Location = change;
            }

            IsRunning = false;
            // The row can be opened now that there is output.
            CommandManager.InvalidateRequerySuggested();
        }

        public void Stop()
        {
            IsRunning = false;
            OnPropertyChanged(nameof(ResultHint));
            OnPropertyChanged(nameof(HasHint));
        }
    }

    /// <summary>
    /// The steps between two pieces of text: tool calls and the reasoning between them, folded into one line that says
    /// what runs now, or what ran. A click shows each step. Answers, approvals and notices stay outside it.
    /// </summary>
    public sealed class StepsItem : ChatItem
    {
        bool _isExpanded;
        bool _isOpen = true;

        public StepsItem() => ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);

        public ObservableCollection<ChatItem> Steps { get; } = new();

        public ICommand ToggleCommand { get; }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (Set(ref _isExpanded, value)) OnPropertyChanged(nameof(Header));
            }
        }

        /// <summary>More steps may follow: the task goes on and nothing else was shown since. Between calls the model works on the next one.</summary>
        public bool IsOpen
        {
            get => _isOpen;
            set
            {
                if (Set(ref _isOpen, value)) Changed();
            }
        }

        public bool IsRunning => Tools.Any(t => t.IsRunning);

        /// <summary>A tool runs, or the model works on the next step.</summary>
        public bool IsActive => IsOpen || IsRunning;

        public bool HasErrors => Tools.Any(t => t.IsError);

        IEnumerable<ToolItem> Tools => Steps.OfType<ToolItem>();

        /// <summary>
        /// "▸ 3 tool calls · read src/A.cs" while that runs, "· thinking..." while the model works on the next step;
        /// then "▸ 3 tool calls: grep ×2, read · 1 failed".
        /// </summary>
        public string Header
        {
            get
            {
                var tools = Tools.ToList();
                var head = (IsExpanded ? "▾ " : "▸ ") + tools.Count + (tools.Count == 1 ? " tool call" : " tool calls");
                if (tools.LastOrDefault(t => t.IsRunning) is { } running) return head + " · " + (running.Progress.Length > 0 ? running.Progress : running.Summary);
                if (IsOpen) return head + " · thinking...";

                var done = tools.Count == 1
                    ? tools[0].Summary
                    : string.Join(", ", tools.GroupBy(t => ToolRegistry.CanonicalName(t.Name))
                        .OrderByDescending(g => g.Count())
                        .Select(g => g.Count() == 1 ? g.Key : $"{g.Key} ×{g.Count()}"));
                int failed = tools.Count(t => t.IsError);
                return head + ": " + done + (failed > 0 ? $" · {failed} failed" : "");
            }
        }

        public void Add(ChatItem step)
        {
            Steps.Add(step);
            step.PropertyChanged += OnStepChanged;
            Changed();
        }

        void OnStepChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(ToolItem.IsRunning) or nameof(ToolItem.IsError) or nameof(ToolItem.Progress)) Changed();
        }

        void Changed()
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(HasErrors));
            OnPropertyChanged(nameof(Header));
        }
    }

    public enum NoticeLevel
    {
        Info,
        Warning,
        Error,
        Success,
    }

    public sealed class NoticeItem : ChatItem
    {
        bool _used;

        /// <param name="actionText">The label of a button under the text that does what the notice suggests, once; or null.</param>
        public NoticeItem(string text, NoticeLevel level, string? actionText = null, Action? action = null)
        {
            Text = text;
            Level = level;
            if (actionText is not null && action is not null)
            {
                ActionText = actionText;
                ActionCommand = new RelayCommand(
                    () =>
                    {
                        _used = true;
                        action();
                    },
                    () => !_used);
            }
        }

        public string Text { get; }
        public NoticeLevel Level { get; }

        public string Icon => Level switch
        {
            NoticeLevel.Warning => Glyphs.Warning,
            NoticeLevel.Error => Glyphs.Error,
            NoticeLevel.Success => Glyphs.Check,
            _ => Glyphs.Info,
        };

        public string? ActionText { get; }
        public ICommand? ActionCommand { get; }
    }

    public enum PermissionState
    {
        Pending,
        Allowed,
        AllowedAlways,
        Rejected,

        /// <summary>The task was stopped before anyone answered.</summary>
        Expired,
        AllowedAutomatically,
    }

    /// <summary>An approval request shown in the conversation; the agent waits until it is answered.</summary>
    public sealed class PermissionItem : ChatItem
    {
        // The action the edit and write tools ask for (ToolContext.AuthorizeAsync).
        const string EditAction = "edit";

        readonly Action<ApprovalDecision> _answer;
        PermissionState _state;
        string _feedback = "";

        public PermissionItem(PermissionRequest request, Action<ApprovalDecision> answer)
        {
            _answer = answer;
            Request = request;
            // An edit's resource is the file, as the view shows it; its line numbers are those after the edit.
            Diff = UnifiedDiff.Parse(request.Preview, request.Action == EditAction ? request.Resource : null);
            CanAlways = request.Remember != RememberApproval.Never;
            AlwaysLabel = request.Action == PermissionEngine.McpStartAction ? "Always (remember)"
                : "Always " + Approval.Subject(request) + (request.Remember == RememberApproval.Session ? " (this session)" : "");
            AlwaysHint = request.Action == PermissionEngine.McpStartAction || request.Remember == RememberApproval.Project
                ? "Saved for this project: it is not asked again, also after a restart." + (request.Action == PermissionEngine.McpStartAction ? "" : " /permissions shows what is saved and deletes it.")
                : "Not asked again until this session ends.";
            if (request.Action == PermissionEngine.CommandAction && CanAlways) AlwaysHint += " Only this exact command line in the working directory (repository root unless another folder is shown) is remembered; changed commands and directories ask again.";
            AllowCommand = new RelayCommand(() => Answer(ApprovalAnswer.Yes), () => IsPending);
            AlwaysCommand = new RelayCommand(() => Answer(ApprovalAnswer.Always), () => IsPending && CanAlways);
            RejectCommand = new RelayCommand(() => Answer(ApprovalAnswer.No), () => IsPending);
        }

        public PermissionRequest Request { get; }
        public string Title => Request.Title;
        public string ApprovalReason => Request.ApprovalReason ?? "";
        public IReadOnlyList<DiffLine> Diff { get; }
        public bool HasDiff => Diff.Count > 0;
        public string AlwaysLabel { get; }
        public string AlwaysHint { get; }

        /// <summary>False for what is asked about each time, such as a file with a key.</summary>
        public bool CanAlways { get; }

        /// <summary>A rejected edit or command can come with a reason for the model; starting an MCP server cannot.</summary>
        public bool CanExplain => Request.Action != PermissionEngine.McpStartAction;

        public ICommand AllowCommand { get; }
        public ICommand AlwaysCommand { get; }
        public ICommand RejectCommand { get; }

        public string Feedback
        {
            get => _feedback;
            set => Set(ref _feedback, value);
        }

        public PermissionState State
        {
            get => _state;
            private set
            {
                if (Set(ref _state, value))
                {
                    OnPropertyChanged(nameof(IsPending));
                    OnPropertyChanged(nameof(ResultText));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsPending => _state == PermissionState.Pending;

        public string ResultText => _state switch
        {
            PermissionState.Allowed => "✓ Allowed: " + Title,
            PermissionState.AllowedAutomatically => "Automatically approved: " + Title,
            PermissionState.AllowedAlways => "✓ Allowed (always): " + Title,
            PermissionState.Rejected => "✗ Rejected: " + Title + (_feedback.Trim().Length > 0 ? "  (" + _feedback.Trim() + ")" : ""),
            PermissionState.Expired => "– Not answered: " + Title,
            _ => "",
        };

        public void Answer(ApprovalAnswer answer)
        {
            if (!IsPending || (answer == ApprovalAnswer.Always && !CanAlways)) return;
            var feedback = answer == ApprovalAnswer.No && CanExplain && _feedback.Trim().Length > 0 ? _feedback.Trim() : null;
            State = answer switch
            {
                ApprovalAnswer.Yes => PermissionState.Allowed,
                ApprovalAnswer.Always => PermissionState.AllowedAlways,
                _ => PermissionState.Rejected,
            };
            _answer(new ApprovalDecision(answer, feedback));
        }

        public void MarkAutomaticallyApproved()
        {
            if (IsPending) State = PermissionState.AllowedAutomatically;
        }

        public void Expire()
        {
            if (IsPending) State = PermissionState.Expired;
        }
    }

    /// <summary>The line under an answer: agent, model, time, steps and context use.</summary>
    public sealed class FooterItem : ChatItem
    {
        public FooterItem(bool isPlan, string text, bool problem)
        {
            IsPlan = isPlan;
            Text = text;
            IsProblem = problem;
        }

        public bool IsPlan { get; }
        public string Text { get; }

        /// <summary>The turn did not complete (stopped, step limit, check failed).</summary>
        public bool IsProblem { get; }
    }

    /// <summary>The diff of a file changed in this session (/changes, /diff, a click in the sidebar).</summary>
    public sealed class DiffItem : ChatItem
    {
        /// <param name="revert">Takes these changes back; null hides the button.</param>
        public DiffItem(string path, string stats, string diffText, ICommand? revert = null)
        {
            RevertCommand = revert;
            Path = path;
            Stats = stats;
            Diff = UnifiedDiff.Parse(diffText, path);
            if (stats != "deleted") Location = FileLocation.FirstChange(Diff) ?? new FileLocation(path);
        }

        public string Path { get; }
        public string Stats { get; }
        public IReadOnlyList<DiffLine> Diff { get; }
        public ICommand? RevertCommand { get; }

        /// <summary>Where the first change is, for the link on the file name; null for a deleted file.</summary>
        public FileLocation? Location { get; }
    }

    // ---- sidebar and home entries ------------------------------------------------------

    public sealed class ChangedFileEntry
    {
        public ChangedFileEntry(string path, string status, int added, int removed, ICommand show, ICommand revert)
        {
            RevertCommand = revert;
            Path = path;
            Status = status;
            Added = added > 0 ? "+" + added : "";
            Removed = removed > 0 ? "-" + removed : "";
            ShowCommand = show;
            if (status != "D") Location = new FileLocation(path);
        }

        public string Path { get; }

        /// <summary>The file to open in the editor; null when it was deleted.</summary>
        public FileLocation? Location { get; }

        public bool HasLocation => Location is not null;

        /// <summary>A (added), M (modified), D (deleted) or "" (unchanged again).</summary>
        public string Status { get; }

        public string Added { get; }
        public string Removed { get; }
        public ICommand ShowCommand { get; }

        /// <summary>Takes back every change to this file.</summary>
        public ICommand RevertCommand { get; }

        /// <summary>What reverting does to this file.</summary>
        public string RevertTip => Status switch
        {
            "A" => "Revert: delete this file (NexaCoder created it)",
            "D" => "Revert: bring this file back",
            _ => "Revert: take back NexaCoder's changes to this file",
        };
    }

    public sealed class LinkEntry
    {
        public LinkEntry(string icon, string title, string detail, ICommand open)
        {
            Icon = icon;
            Title = title;
            Detail = detail;
            OpenCommand = open;
        }

        public string Icon { get; }
        public string Title { get; }
        public string Detail { get; }
        public ICommand OpenCommand { get; }
    }

    /// <summary>A row of the command palette or the session list.</summary>
    public sealed class PickerEntry
    {
        public PickerEntry(string icon, string title, string detail, string hint, Action run)
        {
            Icon = icon;
            Title = title;
            Detail = detail;
            Hint = hint;
            Run = run;
        }

        /// <summary>A character of the icon font (<see cref="Glyphs"/>).</summary>
        public string Icon { get; }

        public string Title { get; }
        public string Detail { get; }

        /// <summary>Right-aligned: a shortcut or a date.</summary>
        public string Hint { get; }

        public Action Run { get; }

        public bool Matches(string query) =>
            query.Length == 0 ||
            query.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).All(word =>
                Title.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 || Detail.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
