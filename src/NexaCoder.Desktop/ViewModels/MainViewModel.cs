using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.Commands;
using NexaCoder.Desktop.Controls;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>
    /// The state of the window: the open folder, its settings and MCP servers, the current session and the conversation.
    /// Every member runs on the UI thread; the agent runs on the thread pool and reports through <see cref="UiObserver"/>.
    /// </summary>
    public sealed partial class MainViewModel : ObservableObject, IDisposable
    {
        const string BusyMessage = "Wait for the current task to finish, or press Esc to stop it.";

        readonly DesktopSettings _settings;
        readonly string _settingsPath;
        readonly UiObserver _observer;
        readonly Action<Action> _post;
        readonly EditorLauncher _editors = new();
        bool _toldEditor;
        string? _initSuggestedFor;
        readonly List<string> _sent = new();
        int _sentIndex = -1;
        AppHost? _app;
        NexaConfig? _config;

        /// <summary>The settings in use, for the tests.</summary>
        internal NexaConfig? Settings => _config;

        CancellationTokenSource? _running;
        OrdinaryRunBudget? _ordinaryRun;
        string? _root;
        string? _branch;
        string _configSources = "";
        bool _isBusy;
        string _busyText = "";
        string _prompt = "";
        bool _showSidebar;
        int _contextTokens;
        bool _contextEstimated;
        PromptSuggestion? _selectedSuggestion;

        // @ completion: the caret in the prompt, and the files of the repository (read in the background, then kept a while).
        int _caret;
        FileSearch? _files;
        DateTime _filesRead;
        bool _readingFiles;
        PickerViewModel? _picker;

        // Requests typed while the agent works; they are sent one by one when it finishes.
        readonly List<string> _queued = new();
        bool _requestRunning;

        readonly DispatcherTimer _busyTimer;
        DateTime _busySince;
        bool _isNarrow;
        bool _sidebarWhenNarrow;
        double _zoom;

        bool? _autoApproveOverride;
        bool? _webOverride;
        bool? _computerOverride;
        string? _wikiShownFor;

        // The server's last token count no longer matches the conversation (after /compact or an /undo that rewound it):
        // the sidebar shows the estimate until the next answer.
        bool _contextStale;
        ServerState _serverState;
        string _serverDetail = "";
        IReadOnlyList<string> _serverModels = Array.Empty<string>();

        public MainViewModel(Action<Action> post, DesktopSettings settings, string settingsPath)
        {
            _settings = settings;
            _settingsPath = settingsPath;
            _post = post;
            _showSidebar = settings.ShowSidebar;
            _zoom = settings.Zoom;
            Feed = new ChatFeed();
            _observer = new UiObserver(Feed, post, () => _app?.Context);
            _observer.UsageReported += usage =>
            {
                _contextStale = false;
                SetContext(usage.PromptTokens, estimated: false);
            };
            Feed.Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsHome));
            // Refresh a dead transport's status without a tool call or a network ping.
            _mcpTimer.Tick += (_, _) => RefreshMcpTransportStatus();
            _busyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _busyTimer.Tick += (_, _) =>
            {
                OnPropertyChanged(nameof(BusyStatus));
                RefreshRunningSubagents();
            };
            Feed.PermissionAdded += item => ShowInSubagent(item);
            Feed.ChoiceAdded += item => ShowInSubagent(item);

            OpenFolderCommand = new RelayCommand(() => RunSafely(PickAndOpenFolderAsync), () => !IsBusy);
            CommandsCommand = new RelayCommand(ShowCommands);
            SessionsCommand = new RelayCommand(ShowSessions, () => HasFolder);
            NewSessionCommand = new RelayCommand(NewSession, () => HasFolder && !IsBusy);
            StopCommand = new RelayCommand(Stop, () => IsBusy);
            ToggleSidebarCommand = new RelayCommand(ToggleSidebar);
            ToggleModeCommand = new RelayCommand(ToggleMode, () => HasFolder && !IsBusy);
            SettingsCommand = new RelayCommand(OpenGeneralSettings);
            PermissionsCommand = new RelayCommand(() => RunPermissions(""));
            ModelCommand = new RelayCommand(() => RunSafely(ShowModelsAsync), () => HasFolder);
            AttachCommand = new RelayCommand(PickAndAttach);
            ReloadCommand = new RelayCommand(() => RunSafely(ReloadAsync), () => HasFolder && !IsBusy);
            TryPicturesCommand = new RelayCommand(TryPicturesAgain, () => HasFolder);
            EditQueueCommand = new RelayCommand(RestoreQueue, () => _queued.Count > 0);
            RefreshRecentFolders();
        }

        /// <summary>What the last check of the LLM server found.</summary>
        public enum ServerState
        {
            Unknown,
            Checking,
            Connected,
            ModelMissing,
            Unreachable,
        }

        // ---- services the window provides -------------------------------------------------

        /// <summary>Shows the folder dialog; null when cancelled.</summary>
        public Func<string?>? PickFolder { get; set; }

        /// <summary>Shows the dialog that chooses files to attach; null or empty when cancelled.</summary>
        public Func<IReadOnlyList<string>?>? PickFiles { get; set; }

        /// <summary>Asks a yes/no question (title, message).</summary>
        public Func<string, string, bool>? Confirm { get; set; }

        public Action? CloseWindow { get; set; }

        /// <summary>Raised when the prompt text was set from code, so the view can put the caret at its end.</summary>
        public event Action? PromptReplaced;

        /// <summary>Raised when a request (with any queued after it) is done, so the view can flash the taskbar button.</summary>
        public event Action? RequestFinished;

        // ---- bindings -------------------------------------------------------------------

        public ChatFeed Feed { get; }
        public ObservableCollection<PromptSuggestion> Suggestions { get; } = new();
        public ObservableCollection<ChangedFileEntry> ChangedFiles { get; } = new();

        /// <summary>Takes back the changes to every file of the list, after asking.</summary>
        public ICommand RevertAllCommand => new RelayCommand(() => Revert("all"));
        public ObservableCollection<LinkEntry> RecentSessions { get; } = new();
        public ObservableCollection<LinkEntry> RecentFolders { get; } = new();

        public ICommand OpenFolderCommand { get; }
        public ICommand CommandsCommand { get; }
        public ICommand SessionsCommand { get; }
        public ICommand NewSessionCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ToggleSidebarCommand { get; }
        public ICommand ToggleModeCommand { get; }
        public ICommand SettingsCommand { get; }
        public ICommand ModelCommand { get; }
        public ICommand EditQueueCommand { get; }
        public ICommand AttachCommand { get; }
        public ICommand ReloadCommand { get; }

        public static string Version =>
            typeof(MainViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

        public string VersionText => "nexacoder " + Version;

        /// <summary>No request in the conversation yet: the logo and the recent sessions show.</summary>
        public bool IsHome => _shownSubagent is null && !Feed.Items.OfType<UserItem>().Any();

        public bool HasFolder => _root is not null;
        public string Root => _root ?? "";
        public string FolderName => _root is null ? "" : Path.GetFileName(_root.TrimEnd('\\', '/'));
        public string Branch => _branch ?? "";
        public string BranchText => _branch is null ? "" : ":" + _branch;
        public string WindowTitle => _root is null ? "NexaCoder" : $"{FolderName} - NexaCoder";

        public string PromptPlaceholder => _root is null
            ? "Open a project folder (ctrl+o), or attach files to ask about (ctrl+u)"
            : _shownSubagent is { } subagent ? (subagent.IsRunning ? "This subagent is still working...  (esc goes back)" : "Ask this subagent something more...  (esc goes back)")
            : IsPlan ? "Ask about the code or plan a change...  (the plan agent does not edit files)" : "Ask anything...  \"Add null checks to OrderService\"";

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (!Set(ref _isBusy, value)) return;
                CommandManager.InvalidateRequerySuggested();
                if (value)
                {
                    _busySince = DateTime.UtcNow;
                    _busyTimer.Start();
                }
                else
                {
                    _busyTimer.Stop();
                }

                OnPropertyChanged(nameof(BusyStatus));
            }
        }

        /// <summary>The running goal, its round and what its checks said last, over the prompt.</summary>
        public string GoalText => _app?.Agent.Session.Goal is { Status: GoalStatus.Running } goal ? goal.Line.Substring("[goal] ".Length) : "";

        public bool HasGoal => GoalText.Length > 0;

        void GoalChanged()
        {
            OnPropertyChanged(nameof(GoalText));
            OnPropertyChanged(nameof(HasGoal));
        }

        public string BusyText
        {
            get => _busyText;
            private set
            {
                if (Set(ref _busyText, value)) OnPropertyChanged(nameof(BusyStatus));
            }
        }

        /// <summary>"Working... 12s" under the prompt while something runs.</summary>
        public string BusyStatus
        {
            get
            {
                if (!_isBusy) return "";
                if (_ordinaryRun is { } ordinary) return ordinary.ProgressText;
                var seconds = (int)(DateTime.UtcNow - _busySince).TotalSeconds;
                return seconds < 1 ? _busyText + "..." : $"{_busyText}... {Seconds(TimeSpan.FromSeconds(seconds), wholeSeconds: true)}";
            }
        }

        public bool HasQueue => _queued.Count > 0;

        public string QueuedText => _queued.Count switch
        {
            0 => "",
            1 => OneLine(_queued[0], 120),
            _ => $"{OneLine(_queued[0], 100)}  (+{_queued.Count - 1} more)",
        };

        /// <summary>Text size; ctrl+= / ctrl+- / ctrl+0 and ctrl+wheel. Remembered.</summary>
        public double Zoom
        {
            get => _zoom;
            set
            {
                if (!Set(ref _zoom, DesktopSettings.ClampZoom(value))) return;
                _settings.Zoom = _zoom;
                _settings.Save(_settingsPath);
            }
        }

        /// <summary>The window is too narrow for the sidebar: it hides unless shown with ctrl+b.</summary>
        public bool IsNarrow
        {
            get => _isNarrow;
            set
            {
                if (!Set(ref _isNarrow, value)) return;
                _sidebarWhenNarrow = false;
                OnPropertyChanged(nameof(SidebarVisible));
            }
        }

        public bool SidebarVisible => _isNarrow ? _sidebarWhenNarrow : _showSidebar;

        public void ToggleSidebar()
        {
            if (_isNarrow)
            {
                _sidebarWhenNarrow = !_sidebarWhenNarrow;
                OnPropertyChanged(nameof(SidebarVisible));
            }
            else
            {
                ShowSidebar = !ShowSidebar;
            }
        }

        public ServerState Server
        {
            get => _serverState;
            private set
            {
                if (Set(ref _serverState, value)) OnPropertyChanged(nameof(ServerText));
            }
        }

        public string ServerText => _serverState switch
        {
            ServerState.Checking => "checking the server...",
            ServerState.Connected => _serverModels.Count > 0 ? $"connected · {_serverModels.Count} model{(_serverModels.Count == 1 ? "" : "s")}" : "connected",
            ServerState.ModelMissing => "the server does not have this model",
            ServerState.Unreachable => "not reachable: " + _serverDetail,
            _ => "",
        };

        public bool IsPlan => _app?.Agent.Session.Mode == AgentMode.Plan;
        public string AgentName => IsPlan ? "Plan" : "Build";
        public string ModelName => _config?.Llm.Model ?? "";
        public string ServerUrl => _config?.Llm.BaseUrl ?? "";
        public string ConfigSources => _configSources;

        public string SessionTitle => _app is null ? "" : _app.Agent.Session.Title is { Length: > 0 } title ? title : "New session";
        public string SessionId => _app?.Agent.Session.Id ?? "";

        public int ContextWindow => _config?.Llm.ContextWindow ?? 0;
        public string ContextText => _app is null ? "" : _contextTokens == 0 ? "0 tokens" : $"{(_contextEstimated ? "~" : "")}{_contextTokens:N0} tokens";
        public double ContextPercent => ContextWindow > 0 ? Math.Min(100, _contextTokens * 100.0 / ContextWindow) : 0;
        public string ContextPercentText => ContextWindow > 0 ? $"{ContextPercent:0}% of {ContextWindow:N0}" : "";

        public string TotalTokensText
        {
            get
            {
                var session = _app?.Agent.Session;
                if (session is null) return "";
                var total = session.TotalPromptTokens + session.TotalCompletionTokens;
                return total > 0 ? $"{total:N0} tokens sent and received" : "";
            }
        }

        public bool AutoApprove
        {
            get => _config?.AutoApprove ?? false;
            set
            {
                if (_config is null) return;
                _config.AutoApprove = value;
                _autoApproveOverride = _config.AutoApprove;
                if (_app is not null) _app.Context.Permissions.AutoApprove = _config.AutoApprove;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AutoApproveScopeText));
                RefreshApprovals();
            }
        }

        public bool AutoApproveAvailable => _config is not null && CompanyPolicy.Current.AllowsAutoApprove;
        public string AutoApproveScopeText => _config is null ? "Open a project to choose approvals." : !AutoApproveAvailable
            ? CompanyPolicy.Current.AutoApproveRefused
            : AutoApprove
                ? "Ordinary edits, builds and tests run without asking. Raw commands, MCP and protected actions still ask."
                : "Ordinary edits, builds and tests ask unless already allowed. Exact Always permissions remain in effect.";

        /// <summary>The web tools (web.enabled): the sidebar's Web switch and /web. The agent sees the change at its next step.</summary>
        public bool WebEnabled
        {
            get => _config?.Web.Enabled ?? false;
            set
            {
                if (_config is null) return;
                _config.Web.Enabled = value;
                _webOverride = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WebText));
            }
        }

        public string WebText =>
            _config is null || !_config.Web.Enabled ? "Off: no internet lookups"
            : WebTools.SearchAvailable(_config.Web.Search) ? $"web_fetch, web_search ({_config.Web.Search.Provider.Trim().ToLowerInvariant()})"
            : "web_fetch only (no web.search service set)";

        public bool ShowSidebar
        {
            get => _showSidebar;
            set
            {
                if (!Set(ref _showSidebar, value)) return;
                _settings.ShowSidebar = value;
                _settings.Save(_settingsPath);
                OnPropertyChanged(nameof(SidebarVisible));
            }
        }

        public string Prompt
        {
            get => _prompt;
            set
            {
                if (!Set(ref _prompt, value ?? "")) return;
                UpdateSuggestions();
                UpdatePictures();
            }
        }

        /// <summary>Where the caret is in the prompt (the window keeps it current), for completing the @ it is in.</summary>
        public int PromptCaret
        {
            get => _caret;
            set
            {
                if (_caret == value) return;
                _caret = value;
                UpdateSuggestions();
            }
        }

        /// <summary>Raised to put the caret at a position of the prompt (after completing an @).</summary>
        public event Action<int>? PromptCaretRequested;

        /// <summary>
        /// Commands after '/' at the start; otherwise files after an '@' the caret is in. This runs for every key and every move
        /// of the caret, so it only starts what takes time, and what is already shown is left alone.
        /// </summary>
        void UpdateSuggestions()
        {
            var commands = SlashCommands.Suggest(_prompt);
            if (commands.Count == 0 && SlashCommands.IsForAgent(_prompt)) commands = SlashCommands.SuggestAgents(_prompt, OwnAgentsNow());
            var token = commands.Count > 0 || _app is null ? null : FileMentions.TokenAt(_prompt, _caret);
            if (token is null)
            {
                StopFileSearch();
                _suggestionsFor = null;
                FilesNote = "";
                ShowSuggestions(commands, keepSelected: false);
                return;
            }

            if (!_readingFiles && (_files is null || DateTime.UtcNow - _filesRead > _filesMaxAge)) ReadFiles();
            FilesNote = _filesSoFar switch { null => "", 0 => "Reading the files...", int count => $"Reading the files: {count:N0} so far..." };
            var key = token.Start + ":" + token.Query;
            bool same = key == _suggestionsFor;
            if (same && ReferenceEquals(_files, _suggestionsFrom)) return;
            _suggestionsFor = key;
            _suggestionsFrom = _files;
            StopFileSearch();
            if (_files is not { } files)
            {
                ShowSuggestions(Array.Empty<PromptSuggestion>(), keepSelected: false);
                return;
            }

            if (files.Work(token.Query) is var work && (work == 0 || work <= SearchedAtOnce))
            {
                ShowFiles(files.Find(token.Query), token.Query, same);
                return;
            }

            // What is shown stays until the search is done: a list that comes and goes with every key is hard to read.
            var search = _fileSearch = new CancellationTokenSource();
            _fileSearchFor = (files, token.Query, same);
            RunSafely(async () =>
            {
                try
                {
                    var found = await Task.Run(() => files.Find(token.Query, search.Token));
                    if (!ReferenceEquals(search, _fileSearch)) return;
                    _fileSearch = null;
                    ShowFiles(found, token.Query, same);
                }
                catch (OperationCanceledException)
                {
                    // Another key came first.
                }
            });
        }

        /// <summary>A search through no more files than this takes about a millisecond: it is done before the key returns. Longer ones run in the background.</summary>
        public int SearchedAtOnce { get; set; } = 3_000;

        /// <summary>The search that runs in the background, and what it is for.</summary>
        CancellationTokenSource? _fileSearch;
        (FileSearch Files, string Query, bool Same) _fileSearchFor;

        void StopFileSearch()
        {
            _fileSearch?.Cancel();
            _fileSearch = null;
        }

        /// <summary>A key that acts on the list (enter, tab, up, down) came while it is being searched: it acts on the matches of what is typed, not of what was typed before.</summary>
        public void FinishSuggestions()
        {
            if (_fileSearch is null) return;
            StopFileSearch();
            var (files, query, same) = _fileSearchFor;
            ShowFiles(files.Find(query), query, same);
        }

        /// <summary>A path typed out in full needs no list, so enter sends the request.</summary>
        void ShowFiles(IReadOnlyList<FileEntry> found, string query, bool keepSelected) =>
            ShowSuggestions(found.Any(m => FileMentions.IsComplete(m, query)) ? Array.Empty<PromptSuggestion>() : found.Select(m => new FileSuggestion(m)).ToArray(), keepSelected);

        /// <summary>
        /// Shows a list, changing only the lines that are not there yet. The best match is highlighted after each key; the one
        /// chosen with up/down stays while the same text is completed.
        /// </summary>
        void ShowSuggestions(IReadOnlyList<PromptSuggestion> items, bool keepSelected)
        {
            var selected = keepSelected ? _selectedSuggestion : null;
            for (int i = 0; i < items.Count; i++)
            {
                if (i == Suggestions.Count) Suggestions.Add(items[i]);
                else if (!Suggestions[i].IsSame(items[i])) Suggestions[i] = items[i];
            }

            while (Suggestions.Count > items.Count) Suggestions.RemoveAt(Suggestions.Count - 1);
            SelectedSuggestion = (selected is null ? null : Suggestions.FirstOrDefault(s => s.IsSame(selected))) ?? Suggestions.FirstOrDefault();
        }

        /// <summary>The @ (its position and text) the file list was made for, and the files it was made from; null when it shows commands or nothing.</summary>
        string? _suggestionsFor;
        FileSearch? _suggestionsFrom;

        /// <summary>The files are read again after this long; longer in a repository that takes long to read.</summary>
        TimeSpan _filesMaxAge = FilesMinAge;

        static readonly TimeSpan FilesMinAge = TimeSpan.FromSeconds(30);

        string _filesNote = "";

        /// <summary>"Reading the files: 12,000 so far", under the list while a large repository is read for the first time.</summary>
        public string FilesNote
        {
            get => _filesNote;
            private set => Set(ref _filesNote, value);
        }

        /// <summary>Reads the files of the repository in the background, then shows the matches for the @ being typed; the first time in a large one, those read so far.</summary>
        void ReadFiles()
        {
            if (_readingFiles || _app is null) return;
            _readingFiles = true;
            var app = _app;
            bool first = _files is null;
            var stop = _filesStop = new CancellationTokenSource();
            if (first) _filesSoFar = 0;

            void Use(List<FileEntry> files, bool all)
            {
                if (!ReferenceEquals(app, _app) || stop.IsCancellationRequested) return;
                _files = new FileSearch(files);
                _filesSoFar = all ? null : files.Count(f => !f.IsDirectory);
                if (FileMentions.TokenAt(_prompt, _caret) is not null) UpdateSuggestions();
            }

            RunSafely(async () =>
            {
                var time = Stopwatch.StartNew();
                try
                {
                    var files = await Task.Run(() => FileMentions.Scan(app.Context.Walker, app.Context.Root,
                        first ? soFar => _post(() => Use(soFar, all: false)) : null, stop.Token));
                    _filesRead = DateTime.UtcNow;
                    _filesMaxAge = TimeSpan.FromSeconds(Math.Max(FilesMinAge.TotalSeconds, time.Elapsed.TotalSeconds * 30));
                    if (ReferenceEquals(stop, _filesStop)) _readingFiles = false;
                    Use(files, all: true);
                }
                catch (OperationCanceledException)
                {
                    // Another folder was opened.
                }
                finally
                {
                    if (ReferenceEquals(stop, _filesStop)) _readingFiles = false;
                }
            });
        }

        CancellationTokenSource? _filesStop;

        /// <summary>How many files a first reading that still runs has read; null when none does.</summary>
        int? _filesSoFar;

        /// <summary>Another folder: what was read of this one is no longer wanted.</summary>
        void ForgetFiles()
        {
            _filesStop?.Cancel();
            _filesStop = null;
            _filesSoFar = null;
            _readingFiles = false;
            StopFileSearch();
            _files = null;
            _suggestionsFor = null;
            FilesNote = "";
        }

        public PromptSuggestion? SelectedSuggestion
        {
            get => _selectedSuggestion;
            set => Set(ref _selectedSuggestion, value);
        }

        public PickerViewModel? Picker
        {
            get => _picker;
            private set => Set(ref _picker, value);
        }

        // ---- folder and settings --------------------------------------------------------

        /// <summary>Opens the folder given on the command line, else the last one used; with neither, the home view asks for one.</summary>
        public async Task StartAsync(string? folder, bool continueLatest)
        {
            var target = folder ?? _settings.LastFolder;
            if (target is null) return;
            if (folder is null && !Directory.Exists(target)) return;
            await OpenFolderAsync(target, continueLatest);
        }

        public async Task PickAndOpenFolderAsync()
        {
            if (BusyGuard()) return;
            var path = PickFolder?.Invoke();
            if (path is not null) await OpenFolderAsync(path);
        }

        /// <summary>/add-dir: opens another folder besides the project; without a path it asks for one, or lists them when none is chosen.</summary>
        void AddDir(string argument)
        {
            if (!Ready() || BusyGuard()) return;
            var (text, ok) = _app!.RunAddDir(argument.Length > 0 ? argument : PickFolder?.Invoke() ?? "");
            Feed.AddNotice(text, ok ? NoticeLevel.Info : NoticeLevel.Warning);
        }

        /// <summary>
        /// What was dropped on the window: a folder is opened as the project, files go into the request with @. With no project
        /// open yet, a solution or a project file opens its folder too.
        /// </summary>
        public async Task DropAsync(IReadOnlyList<string> paths)
        {
            if (OpensFolder(paths)) await OpenFolderAsync(Directory.Exists(paths[0]) ? paths[0] : Path.GetDirectoryName(paths[0])!);
            else await AttachFilesAsync(paths);
        }

        static readonly string[] ProjectFiles = { ".sln", ".slnx", ".csproj", ".vbproj", ".fsproj" };

        /// <summary>Whether dropping these opens a project rather than attaching files.</summary>
        public bool OpensFolder(IReadOnlyList<string> paths) => paths.Count == 1 &&
            (Directory.Exists(paths[0]) || (!HasFolder && File.Exists(paths[0]) && ProjectFiles.Contains(Path.GetExtension(paths[0]), StringComparer.OrdinalIgnoreCase)));

        public void PickAndAttach()
        {
            if (HasFolder && !Ready()) return;
            if (PickFiles?.Invoke() is { Count: > 0 } paths) RunSafely(() => AttachFilesAsync(paths));
        }

        /// <summary>
        /// The folder for questions about files alone, with no project open. The settings and sessions of a folder that is open are kept
        /// in it: nothing of that has to land next to the user's documents.
        /// </summary>
        string FilesFolder => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_settingsPath))!, "file-requests");

        bool IsFilesFolder(string root) => PathUtil.Comparer.Equals(root, PathUtil.Normalize(FilesFolder));

        /// <summary>Opens the folder for files when no project is open; what is written in the prompt stays.</summary>
        async Task OpenFilesFolderAsync()
        {
            if (HasFolder || IsBusy) return;
            Directory.CreateDirectory(FilesFolder);
            var (draft, caret) = (_prompt, _caret);
            await OpenFolderAsync(FilesFolder);
            Prompt = draft;
            _caret = caret;
        }

        /// <summary>Attaches files to the request, also before a project is open.</summary>
        public async Task AttachFilesAsync(IReadOnlyList<string> paths)
        {
            if (paths.Any(p => File.Exists(p) || Directory.Exists(p))) await OpenFilesFolderAsync();
            Attach(paths);
        }

        bool _preparingClipboardTable;

        /// <summary>Only user-pasted large text is examined. Never save a clipboard file or replace the current draft during parsing.</summary>
        public async Task<string?> PrepareClipboardTableAsync(string text)
        {
            if (!ClipboardTable.IsLargeCandidate(text)) return null;
            if (text.Length > ClipboardTable.MaxInputChars)
                throw new InvalidOperationException("Clipboard selection is too large. Paste smaller scenario ranges.");
            var app = _app ?? throw new InvalidOperationException("Open the project folder before pasting a large spreadsheet table.");
            if (_preparingClipboardTable) throw new InvalidOperationException("A clipboard table is already being prepared.");
            _preparingClipboardTable = true;
            try
            {
                var table = await Task.Run(() => ClipboardTable.TryParse(text));
                if (!ReferenceEquals(app, _app))
                    throw new InvalidOperationException("The project or session changed during paste. Paste the same cells again.");
                return table is null ? null : app.ClipboardTables.Add(table);
            }
            finally { _preparingClipboardTable = false; }
        }

        /// <summary>A picture pasted from the clipboard: saved in .nexacoder/pasted, then attached like any other file.</summary>
        public async Task AttachPictureAsync(byte[] png)
        {
            await OpenFilesFolderAsync();
            if (!Ready()) return;
            if (SavePicture(_app!, png, DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)) is { } path) Attach(new[] { path });
        }

        string? SavePicture(AppHost app, byte[] png, string name)
        {
            try
            {
                var folder = Path.Combine(StateDirectory.Ensure(app.Context.Root), "pasted");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, name + ".png");
                for (int n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{name}-{n}.png");
                File.WriteAllBytes(path, png);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Feed.AddNotice("The picture could not be saved: " + ex.Message, NoticeLevel.Error);
                return null;
            }
        }

        /// <summary>
        /// Puts files (or folders) into the prompt as @ mentions, at the caret; they are read when the request is sent. The user
        /// chose them by hand, so one outside the repository is read without asking about the place.
        /// </summary>
        public void Attach(IReadOnlyList<string> paths)
        {
            if (!Ready()) return;
            var context = _app!.Context;
            var added = new List<string>();
            var named = Mentions.Find(_prompt);
            int room = Mentions.MaxPerRequest - named.Count;
            int left = 0;
            foreach (var path in paths)
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    Feed.AddNotice($"{path} was not found, so it is not attached.", NoticeLevel.Warning);
                    continue;
                }

                var full = PathUtil.Normalize(path);
                if (Converted.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase) && File.Exists(full))
                {
                    if (Thumbnail.ToPng(full) is not { } png)
                    {
                        Feed.AddNotice($"{Path.GetFileName(full)} cannot be read as a picture on this PC; save it as .png or .jpg.", NoticeLevel.Warning);
                        continue;
                    }

                    if (SavePicture(_app!, png, Path.GetFileNameWithoutExtension(full)) is not { } saved) continue;
                    full = saved;
                }

                var display = context.Display(full);
                var mention = FileMentions.For(display);
                if (added.Contains(mention) || named.Any(m => m.Text == display)) continue;
                if (added.Count >= room)
                {
                    left++;
                    continue;
                }

                if (File.Exists(full)) context.HandOver(full);
                added.Add(mention);
            }

            if (left > 0)
            {
                Feed.AddNotice($"A request takes {Mentions.MaxPerRequest} files at most: {left} {(left == 1 ? "was" : "were")} left out.", NoticeLevel.Warning);
            }

            if (added.Count == 0) return;
            var (text, caret) = FileMentions.Insert(_prompt, _caret, added);
            _caret = caret;
            Prompt = text;
            PromptCaretRequested?.Invoke(caret);
        }

        /// <summary>Opens a project: reads its settings, starts its MCP servers and starts a session (or continues one).</summary>
        public async Task OpenFolderAsync(string path, bool continueLatest = false, string? sessionId = null)
        {
            if (BusyGuard()) return;
            string root;
            try
            {
                root = AppHost.ResolveRoot(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Feed.AddNotice(ex.Message, NoticeLevel.Error);
                _settings.Forget(path);
                _settings.Save(_settingsPath);
                RefreshRecentFolders();
                return;
            }

            // /reload keeps what /auto or the sidebar switch chose; another folder starts from its own settings.
            bool sameFolder = _root is not null && string.Equals(_root, root, StringComparison.OrdinalIgnoreCase);
            bool? autoApprove = sameFolder ? _autoApproveOverride : null;
            bool? web = sameFolder ? _webOverride : null;
            bool? computer = sameFolder ? _computerOverride : null;
            CloseFolder();
            Feed.Clear();
            _root = root;
            Feed.Root = root;
            _branch = GitInfo.Branch(root);
            if (!IsFilesFolder(root))
            {
                _settings.Remember(root);
                _settings.Save(_settingsPath);
            }

            RefreshRecentFolders();

            var sources = new List<string>();
            var messages = new List<string>();
            try
            {
                _config = AppHost.LoadConfig(root, null, baseUrl: null, sources, messages);
                if (ApprovalsFile is { } approvals) _config.ApprovalsFile = approvals;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _config = null;
                // The company policy is no file the user would fix: its message says what it allows.
                Feed.AddNotice(ex.Message.StartsWith("The company policy", StringComparison.Ordinal) ? ex.Message
                    : $"The settings could not be read: {ex.Message}\nFix the file (/settings opens the one next to the program), then /reload.", NoticeLevel.Error);
                RefreshAll();
                return;
            }

            _configSources = sources.Count > 0 ? string.Join("\n", sources) : "built-in defaults";
            foreach (var message in messages) Feed.AddNotice(message, message.StartsWith("Warning", StringComparison.Ordinal) ? NoticeLevel.Warning : NoticeLevel.Info);
            Feed.ExpandReasoning = _config.Agent.ShowReasoning;
            _configuredOutput = _config.Llm.GivenMaxOutputTokens;
            ApplySight();
            _autoApproveOverride = autoApprove;
            _webOverride = web;
            if (web is bool webOn) _config.Web.Enabled = webOn;
            _computerOverride = computer;
            if (computer is bool computerOn) _config.Computer.Enabled = computerOn;
            if (autoApprove is bool auto) _config.AutoApprove = auto;
            if (_config.AutoApprove)
            {
                Feed.AddNotice("Auto-approve is on: ordinary edits/builds/tests can proceed; raw commands, MCP and protected resources still need their own approval or applicable owner rule. /auto off or the sidebar switch turns it off.", NoticeLevel.Warning);
            }

            RefreshAll();

            await StartMcpAsync(root, _config);

            string? resumeId = sessionId;
            if (resumeId is null && continueLatest)
            {
                try
                {
                    resumeId = SessionStore.ForRepository(root, create: false).Latest();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            if (await CreateSessionAsync(resumeId, mode: null, clearFeed: false)) RunSafely(() => CheckServerAsync(quiet: false));
        }

        void CloseFolder()
        {
            _app?.Dispose();
            _app = null;
            ForgetSubagents();
            ForgetFiles();
            ForgetPictures();
            StopMcp();
            _config = null;
            _root = null;
            _branch = null;
            _configSources = "";
            _serverModels = Array.Empty<string>();
            _serverDetail = "";
            Server = ServerState.Unknown;
            ChangedFiles.Clear();
            RecentSessions.Clear();
        }

        public async Task ReloadAsync()
        {
            if (_root is null || BusyGuard()) return;
            var id = _app?.Agent.Session.Id;
            var saved = id is not null && _app is not null && File.Exists(_app.Store.PathFor(id));
            await OpenFolderAsync(_root, sessionId: saved ? id : null);
        }

        public void OpenSettingsFile()
        {
            var path = AppHost.AppConfigPath;
            if (!File.Exists(path) && !AppHost.TryCreateAppConfig(path))
            {
                Feed.AddNotice($"Could not create {path} (the folder is read-only). Use {NexaConfig.UserConfigPath} instead.", NoticeLevel.Error);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception)
            {
                // No program is set to open .json files.
                Process.Start(new ProcessStartInfo("notepad.exe", "\"" + path + "\"") { UseShellExecute = true });
            }

            Feed.AddNotice($"Opened {path}. Save it, then /reload to use the changes.");
        }

        // ---- the editor -----------------------------------------------------------------

        /// <summary>
        /// Opens a file of the conversation or the sidebar in the editor chosen with /editor, at its line; a folder opens in Explorer.
        /// Relative paths are the project's.
        /// </summary>
        public void OpenInEditor(FileLocation location)
        {
            string full;
            try
            {
                var path = location.Path.Replace('/', Path.DirectorySeparatorChar);
                full = Path.GetFullPath(Path.IsPathRooted(path) || _root is null ? path : Path.Combine(_root, path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Feed.AddNotice($"Cannot open {location.Path}: {ex.Message}", NoticeLevel.Warning);
                return;
            }

            if (Directory.Exists(full))
            {
                NativeMethods.AllowAnyForeground();
                using (Process.Start(new ProcessStartInfo("explorer.exe", EditorLauncher.Quote(full)) { UseShellExecute = false }))
                {
                }

                return;
            }

            if (ImageFile.IsImage(full) && File.Exists(full))
            {
                // In the program Windows opens pictures with: an editor of code shows little of one.
                using (Process.Start(new ProcessStartInfo(full) { UseShellExecute = true }))
                {
                }

                return;
            }

            if (!File.Exists(full))
            {
                Feed.AddNotice($"{location.Path} does not exist (any more).", NoticeLevel.Warning);
                return;
            }

            var root = _root;
            var solution = SolutionToOpen(root);
            RunSafely(async () =>
            {
                try
                {
                    var editor = await _editors.OpenAsync(
                        _settings.Editor, full, location.Line, root, solution, message => _post(() => Feed.AddNotice(message)), CancellationToken.None);
                    if (_toldEditor) return;
                    _toldEditor = true;
                    Feed.AddNotice($"Opened {location} in {editor}. /editor chooses the editor.");
                }
                catch (EditorException ex)
                {
                    Feed.AddNotice(ex.Message, NoticeLevel.Warning);
                }
            });
        }

        /// <summary>The solution to start Visual Studio with: the only one in the project folder; else none, and it opens just the file.</summary>
        static string? SolutionToOpen(string? root)
        {
            if (root is null) return null;
            try
            {
                var solutions = Directory.GetFiles(root, "*.sln", SearchOption.TopDirectoryOnly);
                return solutions.Length == 1 ? solutions[0] : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        async Task ChooseEditorAsync(string argument)
        {
            var installed = await _editors.InstalledAsync();
            if (argument.Length == 0)
            {
                ShowEditors(installed);
                return;
            }

            var choice = EditorLauncher.Resolve(argument, installed, out var problem);
            if (choice is null) Feed.AddNotice(problem ?? "No such editor.", NoticeLevel.Warning);
            else UseEditor(choice, installed);
        }

        void ShowEditors(IReadOnlyList<EditorInfo> installed)
        {
            var current = _settings.Editor;
            string Hint(string id) => id.Equals(current, StringComparison.OrdinalIgnoreCase) ? "current" : "";
            PickerEntry Entry(string title, string detail, string id) => new(Glyphs.Edit, title, detail, Hint(id), () => UseEditor(id, installed));

            var entries = new List<PickerEntry>
            {
                Entry("Automatic", "Visual Studio when it has this project open, else VS Code, else Visual Studio, Notepad++ or Windows", EditorLauncher.Automatic),
            };
            if (installed.Any(e => e.Kind == EditorKind.VisualStudio))
            {
                entries.Add(Entry("Visual Studio", "a running one (the one with this project first), else the newest", EditorLauncher.AnyVisualStudio));
            }

            entries.AddRange(installed.Select(e => Entry(e.Name, e.Program, e.Id)));
            entries.Add(Entry("Windows default", "the app Windows uses for the file type; it does not go to the line", EditorLauncher.WindowsDefault));
            entries.Add(new PickerEntry(
                Glyphs.Terminal, "A command...", "/editor \"C:\\Tools\\editor.exe\" --line {line} {file}", EditorLauncher.IsCommand(current) ? "current" : "", () => SetPrompt("/editor ")));
            OpenPicker("Editor", "Search editors", entries);
        }

        void UseEditor(string choice, IReadOnlyList<EditorInfo> installed)
        {
            _settings.Editor = choice;
            _settings.Save(_settingsPath);
            _toldEditor = true;
            Feed.AddNotice(
                $"Files open in {EditorLauncher.Describe(choice, installed)}. A click on a diff's line number, a changed file's ↗ or an @ file opens it.",
                NoticeLevel.Success);
        }

        // ---- sessions -------------------------------------------------------------------

        /// <summary>
        /// Creates the agent for a new or a saved session. That reads the session and scans the repository, which takes a while in a
        /// big one, so it runs off the UI thread. A saved session that cannot be read gives way to a new one.
        /// </summary>
        async Task<bool> CreateSessionAsync(string? resumeId, AgentMode? mode, bool clearFeed)
        {
            if (_root is null || _config is null) return false;
            string root = _root;
            NexaConfig config = _config;
            var mcp = _mcp;

            // A new session in the same project keeps the folders opened besides it (/add-dir); a saved one has its own.
            var folders = resumeId is null && _app is { } old && old.Root.Equals(root, StringComparison.OrdinalIgnoreCase) ? old.Agent.Session.Folders.Added : null;
            var (next, _, error) = await RunTaskAsync(resumeId is null ? "Starting a session" : "Loading the session",
                _ => Task.FromResult(AppHost.Create(root, config, _observer, mode, resumeId, mcp, folders)));
            if (next is null && error is not null && resumeId is not null)
            {
                Feed.AddNotice($"Session {resumeId} could not be loaded: {error.Message}\nStarting a new session instead.", NoticeLevel.Error);
                (next, _, error) = await RunTaskAsync("Starting a session", _ => Task.FromResult(AppHost.Create(root, config, _observer, mode, null, mcp)));
            }

            if (next is null || !ReferenceEquals(config, _config))
            {
                if (error is not null) Feed.AddNotice(error.Message, NoticeLevel.Error);
                next?.Dispose();
                return false;
            }

            _app?.Dispose();
            _app = next;
            WatchSubagents(next);
            next.Agent.TryPictures = TryPicturesAsync;
            next.Context.Permissions.ApprovalsChanged += () => _post(RefreshApprovals);
            if (clearFeed) Feed.Clear();
            if (next.Resumed is { } saved)
            {
                var session = next.Agent.Session;
                Feed.LoadHistory(session.History, next.Describe, call => UiObserver.LocationOf(call, next.Context));

                // Up in the prompt brings back this session's requests too.
                foreach (var message in session.History)
                {
                    if (message.Role == Roles.User && message.Kind == MessageKind.Normal && !string.IsNullOrWhiteSpace(message.Content)) Remember(message.Content!.Trim());
                }

                var repairs = saved.UncertainToolCalls > 0
                    ? $" Recovery: {saved.UncertainToolCalls} tool outcome(s) unknown. Inspect the workspace in Plan mode; switch to Build only after review. Do not retry unknown operations blindly."
                    : saved.Repairs > 0 ? $" Repaired {saved.Repairs} unmatched tool record(s)." : "";
                Feed.AddNotice($"Continuing session {session.Id} (last used {saved.Updated.LocalDateTime:yyyy-MM-dd HH:mm}).{repairs}" +
                               (session.Folders.Added.Count == 0 ? "" : $"\nAlso open: {string.Join(", ", session.Folders.Added)} (/add-dir remove closes one)."));
            }

            foreach (var notice in next.Notices) Feed.AddNotice(notice, NoticeLevel.Warning);
            if (next.Wiki is not null && !string.Equals(_wikiShownFor, root, StringComparison.OrdinalIgnoreCase))
            {
                _wikiShownFor = root;
                Feed.AddNotice($"Project wiki: {next.WikiStatus}. The agent gets its index and reads pages with wiki_search and wiki_read.");
            }

            // Once per project and run: a project without AGENTS.md starts every session knowing nothing about it.
            if (!next.Instructions.HasRepositoryFile && !string.Equals(_initSuggestedFor, root, StringComparison.OrdinalIgnoreCase) && !IsFilesFolder(root))
            {
                _initSuggestedFor = root;
                Feed.AddNotice(
                    "This project has no AGENTS.md, so every session starts without knowing how to build and work here. " +
                    "/init has the agent look at the project and write one; /remember adds a note to it.",
                    NoticeLevel.Info, "Write AGENTS.md (/init)", () => RunSafely(InitAsync));
            }

            // The files for @ completion: read now, so the list is there when an @ is typed.
            ForgetFiles();
            ReadFiles();
            _picturesFor = "";
            UpdatePictures();

            _contextStale = false;
            _contextTokens = 0;
            RefreshAll();
            return true;
        }

        public void NewSession()
        {
            if (!Ready() || BusyGuard()) return;
            var mode = _app!.Agent.Session.Mode;
            RunSafely(() => CreateSessionAsync(null, mode, clearFeed: true));
        }

        public void ShowSessions() => RunSafely(ShowSessionsAsync);

        async Task ShowSessionsAsync()
        {
            if (!Ready()) return;
            var app = _app!;
            var current = app.Agent.Session.Id;

            // Reading up to 100 saved sessions: off the UI thread.
            var sessions = await Task.Run(() => app.Store.List(100));
            if (!ReferenceEquals(app, _app)) return;
            var entries = sessions
                .Select(s => new PickerEntry(
                    Glyphs.Chat,
                    (s.Id == current ? "● " : "") + (s.Title.Length > 0 ? s.Title : "(no request yet)"),
                    $"{s.Id} · {s.Messages} messages{(s.Mode == AgentMode.Plan ? " · plan" : "")}",
                    s.Updated.LocalDateTime.ToString("MM-dd HH:mm"),
                    () => Resume(s.Id)))
                .ToList();
            OpenPicker("Sessions", "Search sessions", entries);
        }

        public void Resume(string id)
        {
            if (!Ready() || BusyGuard()) return;
            if (id == _app!.Agent.Session.Id) return;
            RunSafely(() => CreateSessionAsync(id, mode: null, clearFeed: true));
        }

        public void SetMode(AgentMode mode)
        {
            if (!Ready() || BusyGuard()) return;
            var app = _app!;
            if (app.Agent.Session.Mode == mode) return;
            app.Agent.Session.SetModeByUser(mode);
            app.Agent.Checkpoint(_observer);
            OnPropertyChanged(nameof(IsPlan));
            OnPropertyChanged(nameof(AgentName));
            OnPropertyChanged(nameof(PromptPlaceholder));
        }

        public void ToggleMode() => SetMode(IsPlan ? AgentMode.Build : AgentMode.Plan);

        // ---- requests -------------------------------------------------------------------

        /// <summary>Enter in the prompt: a /command, or a request for the agent.</summary>
        public async Task SubmitAsync()
        {
            if (_preparingClipboardTable) { Feed.AddNotice("Wait until the clipboard table is ready.", NoticeLevel.Warning); return; }
            var input = Prompt.Trim();
            if (input.Length == 0) return;
            if (PromptInput.IsSlashCommand(input))
            {
                SetPrompt("");
                Remember(input);
                await ExecuteCommandAsync(input);
                return;
            }

            // "C:\Work\orders.xlsx 요약해 줘" needs no project.
            if (!HasFolder && Mentions.ForRequest(input).Any(m => Path.IsPathRooted(m.Text))) await OpenFilesFolderAsync();
            if (!Ready()) return;
            if (IsBusy && !_requestRunning)
            {
                // Starting MCP servers or summarizing: the request stays in the prompt.
                Feed.AddNotice(BusyMessage, NoticeLevel.Warning);
                return;
            }

            if (_shownSubagent is { } subagent)
            {
                await AskSubagentAsync(subagent, input, fromPrompt: true);
                return;
            }

            SetPrompt("");
            Remember(input);
            await SendAsync(input);
        }

        /// <summary>Runs <paramref name="input"/> as a request, or queues it while one runs.</summary>
        async Task SendAsync(string input)
        {
            if (_requestRunning)
            {
                // As OpenCode does: what is typed while the agent works is sent when it finishes.
                _queued.Add(input);
                QueueChanged();
                return;
            }

            await RunWithQueueAsync(() => RunRequestAsync(input));
        }

        /// <summary>Runs a request, and after it those typed in the meantime. <paramref name="request"/> returns whether it ran to its end.</summary>
        async Task RunWithQueueAsync(Func<Task<bool>> request)
        {
            _requestRunning = true;
            try
            {
                Func<Task<bool>>? next = request;
                while (next is not null)
                {
                    var completed = await next();
                    next = null;
                    if (_queued.Count == 0) continue;
                    if (completed && _app is not null)
                    {
                        var queued = _queued[0];
                        _queued.RemoveAt(0);
                        QueueChanged();
                        next = () => RunRequestAsync(queued);
                    }
                    else
                    {
                        // Stopped or failed: the queued requests go back to the prompt rather than run on their own.
                        RestoreQueue();
                    }
                }
            }
            finally
            {
                _requestRunning = false;
            }

            _filesRead = DateTime.MinValue; // the agent may have added files: read them again at the next @
            RequestFinished?.Invoke();
        }

        /// <summary>Sends one request to the agent; true when it ran to its end (not stopped, no error).</summary>
        async Task<bool> RunRequestAsync(string input)
        {
            var app = _app!;
            var isPlan = IsPlan;
            Feed.AddUser(input, isPlan);
            var watch = Stopwatch.StartNew();
            var (done, cancelled, error) = await RunTaskAsync("Working", ct => app.Subagents.RunAsync(input, _observer, ct), app.Config.Agent.RequestTimeoutSeconds);
            var result = done?.Result;
            KeepSight();
            if (error is OrdinaryRunTimeoutException timeout)
            {
                Feed.AddNotice(timeout.Message, NoticeLevel.Warning);
                Feed.AddFooter(isPlan, $"{AgentName} | time limit reached | incomplete | {Seconds(watch.Elapsed)}", problem: true);
                RefreshAll();
                return false;
            }
            if (error is not null) Feed.AddNotice("Error: " + error.Message + ErrorHint(error), NoticeLevel.Error);
            if (done?.Run is { } run) AddSubagentFooter(run, done.Result.Steps, watch.Elapsed);
            else if (result is not null) AddFooter(app, result, watch.Elapsed, isPlan);
            else if (cancelled) Feed.AddFooter(isPlan, $"{AgentName} · stopped after {Seconds(watch.Elapsed)}", problem: true);
            RefreshAll();
            return result is { Reason: AgentStopReason.Completed, Refused: false };
        }

        /// <summary>What to do about an error the agent could not get past.</summary>
        string ErrorHint(Exception error)
        {
            if (error is not LlmException llm) return "";
            if (llm.StatusCode == 404 && error.Message.IndexOf("model", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                RunSafely(() => CheckServerAsync(quiet: false));
                return "\nThe server does not serve this model name: /model picks one it has.";
            }

            if (llm.StatusCode is null) return $"\nIs the server running at {ServerUrl}? /settings changes llm.baseUrl, then /reload.";
            if (llm.StatusCode is 401 or 403) return "\nThe server wants an API key, or refused this one: set llm.apiKey in the settings (/settings, then /reload).";
            return "";
        }

        void QueueChanged()
        {
            OnPropertyChanged(nameof(HasQueue));
            OnPropertyChanged(nameof(QueuedText));
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>Takes the queued requests out of the queue and back into the prompt, to edit or send again.</summary>
        public void RestoreQueue()
        {
            if (_queued.Count == 0) return;
            var text = string.Join("\n\n", _queued);
            _queued.Clear();
            QueueChanged();
            SetPrompt(Prompt.Length == 0 ? text : text + "\n\n" + Prompt);
        }

        // ---- the LLM server -------------------------------------------------------------

        /// <summary>
        /// Asks the server which models it serves (GET /models), without blocking anything: the status shows in the sidebar,
        /// and a notice says what is wrong when the server is not there or does not know the model.
        /// </summary>
        public async Task CheckServerAsync(bool quiet)
        {
            var app = _app;
            if (app is null) return;
            Server = ServerState.Checking;
            IReadOnlyList<string>? models = null;
            LlmException? failure = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                models = await Task.Run(() => app.Llm.ListModelsAsync(timeout.Token));
            }
            catch (LlmException ex)
            {
                failure = ex;
            }
            catch (OperationCanceledException)
            {
                failure = new LlmException("no answer within 8s");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // It answered, but not with a model list (some servers do that). Requests show whether chat works.
                failure = new LlmException("not a model list: " + ex.Message, 200);
            }

            if (_app is null || !ReferenceEquals(app.Config, _config)) return; // another folder since
            if (failure is not null)
            {
                _serverModels = Array.Empty<string>();
                if (failure.StatusCode is not null)
                {
                    // It answered: listing models is not supported there, or needs a key. Requests show the real problem.
                    Server = ServerState.Unknown;
                    _serverDetail = failure.Message;
                    OnPropertyChanged(nameof(ServerText));
                    return;
                }

                _serverDetail = OneLine(failure.Message.Replace("Cannot reach " + app.Config.Llm.BaseUrl + ": ", ""), 120);
                Server = ServerState.Unreachable;
                OnPropertyChanged(nameof(ServerText));
                if (!quiet) Feed.AddNotice($"The LLM server at {app.Config.Llm.BaseUrl} does not answer: {_serverDetail}\nStart it, or fix llm.baseUrl (/settings, then /reload).", NoticeLevel.Warning);
                return;
            }

            _serverModels = models!;
            var model = app.Config.Llm.Model;
            if (_serverModels.Count > 0 && !_serverModels.Contains(model, StringComparer.Ordinal))
            {
                Server = ServerState.ModelMissing;
                OnPropertyChanged(nameof(ServerText));
                var known = string.Join(", ", _serverModels.Take(8)) + (_serverModels.Count > 8 ? ", ..." : "");
                if (!quiet) Feed.AddNotice($"The server has no model named \"{model}\". It serves: {known}\n/model picks one for this run; llm.model in the settings keeps it.", NoticeLevel.Warning);
                return;
            }

            Server = ServerState.Connected;
            OnPropertyChanged(nameof(ServerText));
        }

        /// <summary>The model picker: the models the server lists, the current one marked.</summary>
        public async Task ShowModelsAsync()
        {
            if (!Ready()) return;
            await CheckServerAsync(quiet: true);
            if (_app is null) return;
            var current = _app.Config.Llm.Model;
            if (_serverModels.Count == 0)
            {
                Feed.AddNotice(Server == ServerState.Unreachable
                    ? $"The server at {ServerUrl} does not answer, so its models are not known. Set llm.model in the settings (/settings)."
                    : $"The server did not list its models ({_serverDetail}). Set llm.model in the settings (/settings).", NoticeLevel.Warning);
                return;
            }

            var entries = _serverModels
                .Select(id => new PickerEntry(Glyphs.Model, (id == current ? "● " : "") + id, id == current ? "in use" : "", "", () => UseModel(id)))
                .ToList();
            OpenPicker("Models on " + ServerUrl, "Search models", entries);
        }

        /// <summary>Switches the model for the rest of this run; the settings file is not changed.</summary>
        public void UseModel(string id)
        {
            if (_config is null || BusyGuard()) return;
            if (_config.Llm.Model == id) return;
            _config.Llm.Model = id;
            OnPropertyChanged(nameof(ModelName));
            ApplySight();
            Server = _serverModels.Contains(id, StringComparer.Ordinal) ? ServerState.Connected : Server;
            OnPropertyChanged(nameof(ServerText));
            Feed.AddNotice($"Model: {id} (for this run; to keep it, set \"llm\": {{ \"model\": \"{id}\" }} in the settings).", NoticeLevel.Success);
        }

        // ---- the longest reply -----------------------------------------------------------

        /// <summary>llm.maxOutputTokens of the settings files; null when they do not say.</summary>
        int? _configuredOutput;

        /// <summary>
        /// /output: another longest reply until the settings are read again, or without a number the usual ones to choose from.
        /// It is not saved: what stays is llm.maxOutputTokens in the settings. It counts from the next reply, also while the agent works.
        /// </summary>
        void ChooseOutputLimit(string argument)
        {
            if (!Ready()) return;
            var llm = _config!.Llm;
            int standard = _configuredOutput ?? LlmOptions.DefaultMaxOutputTokens;
            if (argument.Length > 0)
            {
                if (!OutputLimit.TryRead(argument, llm.ContextWindow, out var typed, out var error))
                {
                    Feed.AddNotice(error, NoticeLevel.Warning);
                    return;
                }

                llm.GivenMaxOutputTokens = typed ?? _configuredOutput;
                Feed.AddNotice($"Longest reply: {OutputLimit.Format(llm.MaxOutputTokens)} tokens" +
                    (llm.MaxOutputTokens != standard ? " for this run (to keep it, set llm.maxOutputTokens in the settings)." : _configuredOutput is null ? " (the default)." : " (from the settings file).") +
                    " It counts from the next reply.", NoticeLevel.Success);
                return;
            }

            int current = llm.MaxOutputTokens;
            var entries = new List<PickerEntry>
            {
                new(Glyphs.Refresh, $"Default: {OutputLimit.Format(standard)}", _configuredOutput is null ? "" : "from the settings file", current == standard ? "current" : "", () => ChooseOutputLimit("default")),
            };
            for (int tokens = 2048; tokens <= Math.Min(ContextWindow, 131072); tokens *= 2)
            {
                var number = OutputLimit.Format(tokens);
                entries.Add(new PickerEntry(Glyphs.Length, number, "", tokens == current && current != standard ? "current" : "", () => ChooseOutputLimit(number)));
            }

            entries.Add(new PickerEntry(Glyphs.Edit, "Another number...", $"/output 6000 (up to {OutputLimit.Format(ContextWindow)})", "", () => SetPrompt("/output ")));
            OpenPicker("Longest reply in tokens, thinking included", "Search numbers", entries);
        }

        void AddFooter(AppHost app, AgentRunResult result, TimeSpan elapsed, bool isPlan)
        {
            var parts = new List<string> { isPlan ? "Plan" : "Build", app.Config.Llm.Model, Seconds(elapsed), $"{result.Steps} step{(result.Steps == 1 ? "" : "s")}" };
            if (app.Agent.Session.LastUsage is { } usage) parts.Add($"{usage.PromptTokens:N0} / {app.Config.Llm.ContextWindow:N0} tokens");
            if (RouterOptions.IsOn(app.Config) && app.Agent.Session.LastRoute is { } route) parts.Add($"tools: {route.Kind}{(route.All && route.Widened.Count > 0 ? ", then all" : route.Widened.Count > 0 ? ", then more" : "")}");
            var problem = result.Reason switch
            {
                AgentStopReason.Completed => null,
                AgentStopReason.Cancelled => "stopped",
                AgentStopReason.MaxSteps => "step limit reached (agent.maxSteps)",
                AgentStopReason.DoomLoop => "stopped: the model kept repeating a tool call",
                AgentStopReason.CheckFailed => "automatic check still fails",
                _ => result.Reason.ToString().ToLowerInvariant(),
            };
            if (problem is not null) parts.Add(problem);
            Feed.AddFooter(isPlan, string.Join(" · ", parts), problem is not null);
        }

        static string Seconds(TimeSpan elapsed, bool wholeSeconds = false) =>
            elapsed.TotalSeconds < 60 ? (wholeSeconds ? $"{(int)elapsed.TotalSeconds}s" : $"{elapsed.TotalSeconds:0.0}s") : $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";

        /// <summary>Runs agent work off the UI thread, with Esc to stop it. The result is default when it failed or was stopped.</summary>
        async Task<(T? Result, bool Cancelled, Exception? Error)> RunTaskAsync<T>(string busyText, Func<CancellationToken, Task<T>> work, int? ordinaryTimeoutSeconds = null)
        {
            using var cts = new CancellationTokenSource();
            using var budget = ordinaryTimeoutSeconds is int seconds ? new OrdinaryRunBudget(seconds, cts.Token) : null;
            _running = cts;
            _ordinaryRun = budget;
            _observer.OrdinaryProgress = budget;
            BusyText = busyText;
            IsBusy = true;
            try
            {
                var result = await Task.Run(() => budget is null ? work(cts.Token) : budget.RunAsync(work));
                return (result, false, null);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return (default, true, null);
            }
            catch (Exception ex)
            {
                return (default, false, ex);
            }
            finally
            {
                _observer.Flush();
                Feed.EndRun();
                Feed.PendingPermission?.Expire();
                Feed.PendingChoice?.Expire();
                _observer.OrdinaryProgress = null;
                _ordinaryRun = null;
                _running = null;
                IsBusy = false;
                BusyText = "";
            }
        }

        public void Stop()
        {
            if (_running is { IsCancellationRequested: false } running)
            {
                running.Cancel();
                BusyText = "Stopping";
            }
        }

        // ---- prompt ---------------------------------------------------------------------

        void SetPrompt(string text)
        {
            Prompt = text;
            PromptReplaced?.Invoke();
        }

        void Remember(string input)
        {
            if (_sent.Count == 0 || _sent[_sent.Count - 1] != input) _sent.Add(input);
            _sentIndex = -1;
        }

        /// <summary>The prompt shows a request taken from the history, unchanged.</summary>
        public bool IsBrowsingHistory => _sentIndex >= 0 && _sentIndex < _sent.Count && _sent[_sentIndex] == _prompt;

        /// <summary>Up and Down in an empty or one-line prompt: the requests sent before.</summary>
        public bool BrowseHistory(int direction)
        {
            if (_sent.Count == 0) return false;
            if (_sentIndex < 0)
            {
                if (direction > 0) return false;
                _sentIndex = _sent.Count - 1;
            }
            else
            {
                _sentIndex += direction;
                if (_sentIndex >= _sent.Count)
                {
                    _sentIndex = -1;
                    SetPrompt("");
                    return true;
                }

                _sentIndex = Math.Max(0, _sentIndex);
            }

            SetPrompt(_sent[_sentIndex]);
            return true;
        }

        /// <summary>Esc while suggestions show: hide them and keep what was typed.</summary>
        public void DismissSuggestions()
        {
            StopFileSearch();
            Suggestions.Clear();
            SelectedSuggestion = null;
        }

        public void MoveSuggestion(int delta)
        {
            if (Suggestions.Count == 0) return;
            int index = _selectedSuggestion is null ? 0 : Suggestions.IndexOf(_selectedSuggestion) + delta;
            SelectedSuggestion = Suggestions[(index + Suggestions.Count) % Suggestions.Count];
        }

        /// <summary>Tab or Enter on a suggestion: complete it, and with Enter run it when it needs no argument.</summary>
        public bool AcceptSuggestion(bool run)
        {
            if (_selectedSuggestion is FileSuggestion file && Suggestions.Count > 0)
            {
                // Tab or enter on a file puts its path after the @ (a folder: its path and '/', to go on inside it).
                if (FileMentions.TokenAt(_prompt, _caret) is not { } token) return false;
                var (text, caret) = FileMentions.Complete(_prompt, token, file.Entry);
                _caret = caret;
                Prompt = text;
                PromptCaretRequested?.Invoke(caret);
                return true;
            }

            if (_selectedSuggestion is not SlashCommand command || Suggestions.Count == 0) return false;
            if (run && !command.Argument.StartsWith("<", StringComparison.Ordinal))
            {
                SetPrompt("");
                Remember(command.Name);
                RunSafely(() => ExecuteCommandAsync(command.Name));
            }
            else
            {
                SetPrompt(command.Name + (command.Argument.Length > 0 ? " " : ""));
            }

            return true;
        }

        // ---- commands -------------------------------------------------------------------

        public async Task ExecuteCommandAsync(string input)
        {
            var (name, argument) = SlashCommands.Split(input);
            if (name != "/agent") CloseSubagent(); // what a command says goes into the main conversation
            switch (name)
            {
                case "/help":
                    ShowHelp();
                    break;
                case "/exit":
                    CloseWindow?.Invoke();
                    break;
                case "/open":
                    if (argument.Length > 0) await OpenFolderAsync(argument.Trim('"'));
                    else await PickAndOpenFolderAsync();
                    break;
                case "/add-dir":
                    AddDir(argument);
                    break;
                case "/attach":
                    if (argument.Length == 0) PickAndAttach();
                    else await AttachFilesAsync(new[] { _app is null ? argument.Trim('"') : _app.Context.ResolvePath(argument) });
                    break;
                case "/settings":
                    if (argument.Equals("raw", StringComparison.OrdinalIgnoreCase)) OpenRawSettings("");
                    else if (argument.Equals("raw personal", StringComparison.OrdinalIgnoreCase)) OpenRawSettings(NexaConfig.ExistingFile(NexaConfig.UserConfigPath));
                    else if (argument.Equals("raw models", StringComparison.OrdinalIgnoreCase)) OpenRawSettings(Path.Combine(NexaConfig.UserFolder,"models.json"));
                    else OpenGeneralSettings();
                    break;
                case "/reload":
                    await ReloadAsync();
                    break;
                case "/new":
                    NewSession();
                    break;
                case "/sessions":
                    if (argument.Length > 0) ResumeMatching(argument);
                    else ShowSessions();
                    break;
                case "/undo":
                    UndoRedo(redo: false);
                    break;
                case "/redo":
                    UndoRedo(redo: true);
                    break;
                case "/plan":
                    SetMode(AgentMode.Plan);
                    break;
                case "/build":
                    SetMode(AgentMode.Build);
                    break;
                case "/compact":
                    await CompactAsync();
                    break;
                case "/init":
                    await InitAsync();
                    break;
                case "/remember":
                    RememberNote(argument);
                    break;
                case "/memory":
                    ShowMemory(argument);
                    break;
                case "/revert":
                    Revert(argument);
                    break;
                case "/changes":
                    ShowChanges("");
                    break;
                case "/diff":
                    if (argument.Length == 0) Feed.AddNotice("Usage: /diff <file> (a part of the path is enough). /changes shows every changed file.", NoticeLevel.Warning);
                    else ShowChanges(argument);
                    break;
                case "/web":
                    SetWeb(argument);
                    break;
                case "/computer":
                    SetComputer(argument);
                    break;
                case "/auto":
                    SetAutoApprove(argument);
                    break;
                case "/permissions":
                    RunPermissions(argument);
                    break;
                case "/model":
                    if (argument.Length > 0)
                    {
                        if (Ready()) UseModel(argument);
                    }
                    else
                    {
                        await ShowModelsAsync();
                    }

                    break;
                case "/output":
                    ChooseOutputLimit(argument.Trim());
                    break;
                case "/editor":
                    await ChooseEditorAsync(argument);
                    break;
                case "/status":
                    ShowStatus();
                    break;
                case "/mcp":
                    await RunMcpCommandAsync(argument.Trim());
                    break;
                case "/goal":
                    await GoalAsync(argument.Trim());
                    break;
                case "/skills":
                    if (Ready()) Feed.AddNotice(_app!.Agent.Skills?.Describe(_app.Config) ?? "No skills.");
                    break;
                case "/agent":
                    await RunAgentCommandAsync(argument);
                    break;
                case "/tools":
                    if (Ready()) Feed.AddNotice(_app!.Agent.RunToolsCommand(argument));
                    break;
                default:
                    Feed.AddNotice($"Unknown command {name}. /help lists the commands.", NoticeLevel.Warning);
                    break;
            }
        }

        /// <summary>/goal: alone, how far the goal came; resume, undo, clear; or a new goal, with checks or with proposed ones.</summary>
        async Task GoalAsync(string argument)
        {
            if (!Ready()) return;
            var app = _app!;
            var session = app.Agent.Session;
            if (argument.Length == 0)
            {
                Feed.AddNotice(session.Goal?.Describe() ?? "No goal. Start one: /goal Add cancel to OrderService --check build --check \"test OrderTests\"\n" + GoalChecks.Help);
                return;
            }

            if (BusyGuard()) return;
            var runner = new GoalRunner(app.Agent, app.Config.Agent.Goal);
            runner.Changed += _ => _post(GoalChanged);
            switch (argument.ToLowerInvariant())
            {
                case "clear":
                    session.Goal = null;
                    app.Agent.Checkpoint(_observer);
                    Feed.AddNotice("The goal is forgotten; its changes stay.");
                    return;
                case "undo":
                    UndoGoal(app);
                    return;
                case "resume":
                    await RunGoalAsync("/goal resume", ct => runner.ResumeAsync(_observer, ct));
                    return;
            }

            GoalSpec spec;
            try
            {
                if (IsPlan) throw new ArgumentException("The Plan agent cannot change files: switch to Build (tab) first.");
                if (argument.Contains("--check")) spec = GoalSpec.Parse(argument);
                else if (GoalSpec.HasPersistentFlag(argument) || app.Config.Agent.Goal.CumulativeLimits)
                    throw new ArgumentException("Persistent goals require explicit --check conditions.");
                else
                {
                    var (proposed, cancelled, error) = await RunTaskAsync("Choosing checks", ct => runner.ProposeChecksAsync(argument, ct));
                    if (cancelled) return;
                    if (error is not null) throw new ArgumentException(error.Message);
                    spec = GoalSpec.Create(argument, proposed!);
                    if (Confirm is not null && !Confirm("Goal", spec.Goal + "\n\nThe goal is reached when these pass:\n" + spec.ListChecks() + "\n\nStart?"))
                    {
                        Feed.AddNotice("Not started. Give your own with --check. " + GoalChecks.Help);
                        return;
                    }
                }
            }
            catch (ArgumentException ex)
            {
                Feed.AddNotice(ex.Message, NoticeLevel.Warning);
                return;
            }

            await RunGoalAsync(spec.Goal + "\n" + spec.ListChecks(), ct => runner.StartAsync(spec, _observer, ct));
        }

        async Task RunGoalAsync(string shown, Func<CancellationToken, Task<GoalState>> run)
        {
            Feed.AddUser(shown, isPlan: false);
            _requestRunning = true; // what is typed meanwhile waits
            try
            {
                var (state, _, error) = await RunTaskAsync("Working toward the goal", run);
                if (error is not null) Feed.AddNotice(error is InvalidOperationException ? error.Message : "Error: " + error.Message + ErrorHint(error), NoticeLevel.Error);
                if (state is not null) Feed.AddNotice(state.Describe(), state.Status == GoalStatus.Done ? NoticeLevel.Success : NoticeLevel.Warning);
            }
            finally
            {
                _requestRunning = false;
            }

            GoalChanged();
            RestoreQueue();
            RefreshAll();
            _filesRead = DateTime.MinValue;
            RequestFinished?.Invoke();
        }

        void UndoGoal(AppHost app)
        {
            var undo = app.Agent.Undo;
            if (app.Agent.Session.Goal is not { } goal || undo.PlanUndo() is not { } newest || newest.Turn < goal.StartTurn)
            {
                Feed.AddNotice("No goal to undo.", NoticeLevel.Warning);
                return;
            }

            int lastRound = goal.Rounds.Count == 0 ? goal.StartTurn : goal.Rounds[goal.Rounds.Count - 1].Turn;
            var lost = undo.ConflictsSince(goal.StartTurn).Select(f => app.Context.Display(f) + "  (changed since: those changes will be lost)").ToList();
            if (newest.Turn > lastRound) lost.Add("Requests after the goal are taken back too.");
            if (lost.Count > 0 && Confirm is not null && !Confirm("Undo", string.Join("\n", lost) + "\n\nUndo anyway?"))
            {
                Feed.AddNotice("Nothing changed.", NoticeLevel.Warning);
                return;
            }

            var outcome = undo.UndoSince(goal.StartTurn);
            if (outcome.Failed.Count == 0) app.Agent.Session.Goal = null;
            app.Agent.Checkpoint(_observer);
            _contextStale = true;
            Feed.Clear();
            Feed.LoadHistory(app.Agent.Session.History, app.Describe, call => UiObserver.LocationOf(call, app.Context));
            var text = $"Took back the goal: {outcome.Changed.Count} file{(outcome.Changed.Count == 1 ? "" : "s")} restored. /redo puts back one round at a time. What commands did is not undone.";
            foreach (var failure in outcome.Failed) text += "\n  could not put back " + failure;
            Feed.AddNotice(text, outcome.Failed.Count > 0 ? NoticeLevel.Error : NoticeLevel.Success);
            RefreshAll();
        }

        /// <summary>/init: the agent looks at the repository and writes AGENTS.md, which every later request reads.</summary>
        async Task InitAsync()
        {
            if (!Ready()) return;
            if (IsPlan)
            {
                Feed.AddNotice("The Plan agent cannot write files: switch to Build (tab), then /init.", NoticeLevel.Warning);
                return;
            }

            if (IsBusy && !_requestRunning)
            {
                Feed.AddNotice(BusyMessage, NoticeLevel.Warning);
                return;
            }

            await SendAsync(ProjectInstructions.InitRequest);
        }

        /// <summary>/remember [--user] &lt;note&gt;: adds a line to AGENTS.md, which every later request reads. Alone: which files it reads.</summary>
        void RememberNote(string argument)
        {
            if (!Ready()) return;
            var instructions = _app!.Instructions;
            var (note, user) = ProjectInstructions.ParseRemember(argument);
            if (note.Length == 0)
            {
                var files = instructions.ExistingFiles;
                Feed.AddNotice(
                    (files.Count == 0 ? "No AGENTS.md yet: /init writes one." : "The agent reads: " + string.Join(", ", files)) +
                    $"\n/remember <note> adds a line to {instructions.RepositoryFile}; /remember --user <note> to {ProjectInstructions.UserFilePath}, for every repository.");
                return;
            }

            try
            {
                var path = instructions.Remember(note, user);
                Feed.AddNotice($"Saved to {path}. Every request reads it from now on.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Feed.AddNotice("Could not save the note: " + ex.Message, NoticeLevel.Warning);
            }
        }

        /// <summary>/memory shows .nexacoder/memory.md, what the model saved with its remember tool; /memory clear deletes it.</summary>
        void ShowMemory(string argument)
        {
            if (!Ready()) return;
            var app = _app!;
            var memory = app.Memory;
            if (argument.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Feed.AddNotice(memory.Clear() ? $"Deleted {memory.FilePath}. Sessions started from now on begin without it." : "Nothing is saved.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Feed.AddNotice("Could not delete it: " + ex.Message, NoticeLevel.Warning);
                }

                return;
            }

            if (argument.Length > 0)
            {
                Feed.AddNotice("Usage: /memory shows what the model saved for later sessions; /memory clear deletes it.", NoticeLevel.Warning);
                return;
            }

            var off = app.Config.Agent.Memory ? "" : "agent.memory is off: the model has no remember tool and does not read this file.\n";
            var text = memory.Read();
            Feed.AddNotice(text.Length == 0
                ? off + $"Nothing saved yet. The model saves facts about this project with its remember tool, in {memory.FilePath}."
                : off + memory.FilePath + ":\n" + text + "\nEdit the file to change it, or /memory clear to delete it. A new session reads it.");
        }

        void ResumeMatching(string part)
        {
            if (!Ready()) return;
            var id = _app!.Store.Resolve(part, out var problem);
            if (id is null) Feed.AddNotice(problem ?? "No such session.", NoticeLevel.Warning);
            else Resume(id);
        }

        void SetWeb(string argument)
        {
            if (_config is null)
            {
                Ready();
                return;
            }

            WebEnabled = argument.ToLowerInvariant() switch
            {
                "on" => true,
                "off" => false,
                _ => !WebEnabled,
            };
            Feed.AddNotice(WebEnabled
                ? $"Web on: {WebText}. Each page asks first (web.allowDomains and \"Always\" skip that); after web content is read, commands ask again."
                : "Web off: the agent has no web tools.");
        }

        void SetComputer(string argument)
        {
            if (_config is null)
            {
                Ready();
                return;
            }

            _config.Computer.Enabled = argument.ToLowerInvariant() switch
            {
                "on" => true,
                "off" => false,
                _ => !_config.Computer.Enabled,
            };
            _computerOverride = _config.Computer.Enabled;
            Feed.AddNotice(ScreenTools.StateText(_config));
        }

        void SetAutoApprove(string argument)
        {
            if (_config is null)
            {
                Ready();
                return;
            }

            AutoApprove = argument.ToLowerInvariant() switch
            {
                "on" => true,
                "off" => false,
                _ => !AutoApprove,
            };
            Feed.AddNotice(AutoApprove
                ? "Auto-approve on: ordinary edits/builds/tests can proceed; raw commands, MCP and protected actions still need their own approval or applicable owner rule."
                : CompanyPolicy.Current.AllowsAutoApprove ? "Auto-approve off: each edit and command asks first, unless defaultPermissions allows it."
                : "Auto-approve stays off. " + CompanyPolicy.Current.AutoApproveRefused);
        }

        public void UndoRedo(bool redo)
        {
            if (!Ready() || BusyGuard()) return;
            var undo = _app!.Agent.Undo;
            var plan = redo ? undo.PlanRedo() : undo.PlanUndo();
            if (plan is null) Feed.AddNotice(redo ? "Nothing to redo." : "Nothing to undo.", NoticeLevel.Warning);
            else TakeBack(plan);
        }

        /// <summary>/revert: the changes to one file (a part of its path is enough), or with "all" to every file.</summary>
        void Revert(string argument)
        {
            if (!Ready() || BusyGuard()) return;
            var app = _app!;
            var undo = app.Agent.Undo;
            bool all = argument.Equals("all", StringComparison.OrdinalIgnoreCase);
            var files = all ? undo.ChangedFiles() : argument.Length == 0 ? Array.Empty<ChangedFile>() : undo.Matching(argument);
            if (undo.ChangedFiles().Count == 0) Feed.AddNotice("No files changed in this session yet.", NoticeLevel.Warning);
            else if (argument.Length == 0) Feed.AddNotice("Usage: /revert <file> (a part of the path is enough), or /revert all. /changes shows every changed file.", NoticeLevel.Warning);
            else if (files.Count == 0) Feed.AddNotice($"No changed file matches '{argument}'.", NoticeLevel.Warning);
            else if (files.Count > 1 && !all)
            {
                Feed.AddNotice($"'{argument}' matches {files.Count} files. Which one?\n  " + string.Join("\n  ", files.Select(f => app.Context.Display(f.Target))), NoticeLevel.Warning);
            }
            else RevertFiles(files.Select(f => f.Target).ToList());
        }

        void RevertFiles(IReadOnlyList<string> targets)
        {
            if (!Ready() || BusyGuard()) return;
            if (_app!.Agent.Undo.PlanRevert(targets) is { } plan) TakeBack(plan);
            else Feed.AddNotice("Those changes were taken back already.", NoticeLevel.Warning);
        }

        /// <summary>The button under the notice of a revert.</summary>
        void PutBack(object undone)
        {
            if (!Ready() || BusyGuard()) return;
            if (_app!.Agent.Undo.PlanRedo(undone) is { } plan) TakeBack(plan);
            else Feed.AddNotice("These changes cannot be put back any more: that works until the next request. When something else was undone after them, /redo puts that back first.", NoticeLevel.Warning);
        }

        void TakeBack(UndoPlan plan)
        {
            var app = _app!;
            var undo = app.Agent.Undo;
            bool redo = plan.IsRedo;
            var sb = new StringBuilder();
            var what = plan.IsRevert ? "the changes to " + (plan.Files.Count == 1 ? app.Context.Display(plan.Files[0].Target) : plan.Files.Count + " files")
                : plan.Turn > 0 ? $"request #{plan.Turn}" : "the changes of an earlier version of this session";
            sb.Append(redo ? "Redo " : "Undo ").Append(what);
            if (plan.Request is not null) sb.Append(": ").Append(OneLine(plan.Request, 80));
            foreach (var file in plan.Files)
            {
                if (plan.IsRevert && plan.Files.Count == 1 && file.Source is not null && !file.ChangedSince) break; // the first line says it all
                var action = file.Source is null ? "delete" : redo ? "re-apply" : "restore";
                sb.Append("\n  ").Append(action).Append(' ').Append(app.Context.Display(file.Target));
                if (file.ChangedSince) sb.Append("  (changed since: those changes will be lost)");
            }

            if (plan.Files.Count == 0) sb.Append("\n  (no file changes)");
            if (plan.Commands.Count > 0) sb.Append("\n  Not undone: what these commands did: ").Append(string.Join("; ", plan.Commands.Select(c => OneLine(c, 60))));

            bool several = plan.IsRevert && !redo && plan.Files.Count > 1;
            if ((plan.HasConflicts || several) && Confirm is not null &&
                !Confirm(redo ? "Redo" : "Undo", sb + "\n\n" + (redo ? "Redo anyway?" : plan.HasConflicts ? "Undo anyway?" : "Undo all of these?")))
            {
                Feed.AddNotice("Nothing changed.", NoticeLevel.Warning);
                return;
            }

            var outcome = redo ? undo.Redo(plan) : undo.Undo(plan);
            app.Agent.Checkpoint(_observer);

            if (plan.RewindsConversation)
            {
                _contextStale = true;
                Feed.Clear();
                Feed.LoadHistory(app.Agent.Session.History, app.Describe, call => UiObserver.LocationOf(call, app.Context));
            }

            foreach (var failure in outcome.Failed) sb.Append("\n  could not put back ").Append(failure);
            if (!redo && plan.RewindsConversation && plan.Request is not null && Prompt.Length == 0)
            {
                // As OpenCode does: the request comes back to the prompt, to edit and send again.
                SetPrompt(plan.Request);
                sb.Append("\nThe request is back in the prompt. /redo puts everything back.");
            }

            if (plan.IsRevert && outcome.Changed.Count > 0) sb.Remove(0, 5).Insert(0, redo ? "Put back " : "Took back ");
            var level = outcome.Failed.Count > 0 ? NoticeLevel.Error : NoticeLevel.Success;
            if (plan.IsRevert && outcome.Undone is { } undone) Feed.AddNotice(sb.ToString(), level, "Put the changes back", () => PutBack(undone));
            else Feed.AddNotice(sb.ToString(), level);
            RefreshAll();
        }

        public async Task CompactAsync()
        {
            if (!Ready() || BusyGuard()) return;
            var app = _app!;
            var summariesBefore = app.Agent.Session.Summaries;

            // The agent reports itself what happened: "Summarized N messages", "Nothing to summarize yet." or why it failed.
            var (_, cancelled, error) = await RunTaskAsync("Summarizing", ct => app.Agent.CompactAsync(_observer, ct));
            if (error is not null) Feed.AddNotice("Error: " + error.Message, NoticeLevel.Error);
            else if (cancelled) Feed.AddNotice("Stopped.", NoticeLevel.Warning);
            else if (app.Agent.Session.Summaries != summariesBefore)
            {
                var summary = app.Agent.Session.History[0].Content ?? "";
                Feed.AddNotice("What the model keeps of the conversation:\n" + summary.Substring(Math.Min(summary.Length, Compactor.SummaryHeader.Length)).Trim(), NoticeLevel.Success);
                _contextStale = true;
            }

            RefreshAll();
        }

        /// <summary>The diffs of the changed files whose path contains <paramref name="filter"/> (all with ""), or of exactly that file.</summary>
        public void ShowChanges(string filter, bool exact = false)
        {
            // The agent adds to the list of changes while it works: read it when it is done.
            if (!Ready() || BusyGuard()) return;
            var app = _app!;
            var files = app.Agent.Undo.ChangedFiles();
            if (filter.Length > 0)
            {
                var wanted = filter.Replace('\\', '/');
                files = files.Where(f =>
                {
                    var path = app.Context.Display(f.Target).Replace('\\', '/');
                    return exact ? path.Equals(wanted, StringComparison.OrdinalIgnoreCase) : path.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0;
                }).ToList();
            }

            if (files.Count == 0)
            {
                Feed.AddNotice(filter.Length > 0 ? $"No changed file matches '{filter}'." : "No files changed in this session yet.", NoticeLevel.Warning);
                return;
            }

            foreach (var file in files)
            {
                var display = app.Context.Display(file.Target);
                try
                {
                    var diff = file.Diff(display);
                    var stats = !file.Exists ? "deleted" : file.Original is null ? $"new · +{diff.Added}" : $"+{diff.Added} -{diff.Removed}";
                    if (diff.Added + diff.Removed == 0 && file.Exists) Feed.AddNotice($"{display}: unchanged again");
                    else Feed.AddDiff(display, stats, diff.Text, RevertCommand(file.Target));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Feed.AddNotice($"{display}: {ex.Message}", NoticeLevel.Error);
                }
            }
        }

        void ShowStatus()
        {
            // The conversation and the list of changes grow while the agent works: read them when it is done.
            if (!Ready() || BusyGuard()) return;
            var app = _app!;
            var session = app.Agent.Session;
            var estimated = TokenEstimator.Estimate(session.History);
            Feed.AddNotice(
                $"Session {session.Id}, {AgentName} agent, {session.History.Count} messages (~{estimated:N0} tokens), " +
                $"{session.Summaries} summar{(session.Summaries == 1 ? "y" : "ies")}, {app.Agent.Undo.ChangedFiles().Count} changed file(s).\n" +
                $"Model {app.Config.Llm.Model} at {app.Config.Llm.BaseUrl}, context {app.Config.Llm.ContextWindow:N0} tokens, replies up to {OutputLimit.Format(app.Config.Llm.MaxOutputTokens)}, " +
                $"last prompt {session.LastUsage?.PromptTokens.ToString("N0") ?? "?"} tokens.\n" +
                app.Agent.DescribePromptCost() + "\n" +
                $"Automatic check: {app.Config.Build.Verify}. Compaction: {app.Config.Agent.Compaction}. Auto-approve: {(AutoApprove ? "on" : "off")}.\n" +
                $"Instructions: {InstructionFiles(app)}\n" +
                $"Memory: {app.Memory.Describe(app.Config.Agent.Memory)}\n" +
                $"Wiki: {app.WikiStatus}\n" +
                (CompanyPolicy.Current.Exists ? $"Company policy: {CompanyPolicy.Current.Summary}\n" : "") +
                (session.Folders.Added.Count == 0 ? "" : $"Also open: {string.Join(", ", session.Folders.Added)}\n") +
                $"Settings: {_configSources.Replace("\n", ", ")}\nSaved: {app.Store.PathFor(session.Id)}\nLog:   {app.Log.FilePath}");
        }

        static string InstructionFiles(AppHost app)
        {
            var files = app.Instructions.ExistingFiles;
            return files.Count == 0 ? "none (/init writes AGENTS.md)" : string.Join(", ", files);
        }

        void ShowHelp()
        {
            var sb = new StringBuilder("Keys: enter send · shift+enter new line · tab switch Build/Plan · esc stop · up/down earlier requests\n");
            sb.Append("      ctrl+p commands · ctrl+n new session · ctrl+l sessions · ctrl+o open folder · ctrl+b sidebar\n");
            sb.Append("Files: @ and a name or path sends that file with the request (@src/A.cs, @A.cs, @src/A.cs:10-40); tab completes it\n");
            sb.Append("       ctrl+u chooses files; files dropped on the window, or files and screenshots pasted with ctrl+v, are attached too\n");
            sb.Append("Approvals: enter allow once · a always · esc reject (type a reason first to tell the model why)\n");
            sb.Append("Subagents: /agent and a task starts one; a click on it in the sidebar shows its conversation, esc goes back\n");
            sb.Append("Editor: a click on a diff's line number, a changed file's ↗ or an @ file opens it at the line; /editor chooses the editor\n\nCommands:\n");
            foreach (var command in SlashCommands.All) sb.Append("  ").Append(command.Usage.PadRight(18)).Append(command.Description).Append('\n');
            Feed.AddNotice(sb.ToString().TrimEnd());
        }

        // ---- pickers --------------------------------------------------------------------

        public void ShowCommands()
        {
            var entries = new List<PickerEntry>();
            foreach (var command in SlashCommands.All)
            {
                var name = command.Name;
                Action run = command.Argument.StartsWith("<", StringComparison.Ordinal)
                    ? () => SetPrompt(name + " ")
                    : () => RunSafely(() => ExecuteCommandAsync(name));
                entries.Add(new PickerEntry(command.Icon, command.Description, command.Usage, command.Shortcut, run));
            }

            entries.Add(new PickerEntry(Glyphs.Sidebar, "Show or hide the sidebar", "", "ctrl+b", ToggleSidebar));
            entries.Add(new PickerEntry(Glyphs.TextSize, "Larger text", "", "ctrl+=", () => Zoom += 0.1));
            entries.Add(new PickerEntry(Glyphs.TextSize, "Smaller text", "", "ctrl+-", () => Zoom -= 0.1));
            entries.Add(new PickerEntry(Glyphs.TextSize, "Normal text size", "", "ctrl+0", () => Zoom = 1.0));
            if (_settings.RecentFolders.Count > 0) entries.Add(new PickerEntry(Glyphs.Folder, "Open a recent folder", "", "", ShowRecentFolders));
            OpenPicker("Commands", "Search commands", entries);
        }

        public void ShowRecentFolders()
        {
            var entries = _settings.RecentFolders
                .Select(f => new PickerEntry(Glyphs.Folder, Path.GetFileName(f.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : f, f, "", () => RunSafely(() => OpenFolderAsync(f))))
                .ToList();
            OpenPicker("Recent folders", "Search folders", entries);
        }

        void OpenPicker(string title, string placeholder, IReadOnlyList<PickerEntry> entries)
        {
            Picker = new PickerViewModel(title, placeholder, entries, entry =>
            {
                Picker = null;
                entry.Run();
            });
        }

        public void ClosePicker() => Picker = null;

        // ---- refresh --------------------------------------------------------------------

        void SetContext(int tokens, bool estimated)
        {
            _contextTokens = tokens;
            _contextEstimated = estimated;
            OnPropertyChanged(nameof(ContextText));
            OnPropertyChanged(nameof(ContextPercent));
            OnPropertyChanged(nameof(ContextPercentText));
            OnPropertyChanged(nameof(TotalTokensText));
        }

        void RefreshAll()
        {
            foreach (var name in new[]
            {
                nameof(HasFolder), nameof(Root), nameof(FolderName), nameof(Branch), nameof(BranchText), nameof(WindowTitle), nameof(PromptPlaceholder),
                nameof(IsPlan), nameof(AgentName), nameof(ModelName), nameof(ServerUrl), nameof(ConfigSources), nameof(SessionTitle),
                nameof(SessionId), nameof(ContextWindow), nameof(AutoApprove), nameof(AutoApproveAvailable), nameof(AutoApproveScopeText), nameof(WebEnabled), nameof(WebText), nameof(IsHome), nameof(McpSidebarSummary),
            })
            {
                OnPropertyChanged(name);
            }

            if (_app?.Agent.Session is { } session)
            {
                if (session.LastUsage is { } usage && !_contextStale) SetContext(usage.PromptTokens, estimated: false);
                else SetContext((int)(TokenEstimator.Estimate(session.History) * session.EstimateScale), estimated: true);
            }
            else
            {
                SetContext(0, estimated: false);
            }

            RefreshChangedFiles();
            RefreshRecentSessions();
            RefreshApprovals();
            RefreshMcp();
            CommandManager.InvalidateRequerySuggested();
        }

        // Bumped by each refresh, so a slower earlier one does not overwrite a newer result.
        int _changedFilesVersion;
        int _recentSessionsVersion;

        /// <summary>
        /// The sidebar's changed files with their +/- counts. Counting means reading each file and diffing it (big files take a
        /// while), so that part runs off the UI thread. The list of changes is read here, while the agent does not change it.
        /// </summary>
        ICommand RevertCommand(string target) => new RelayCommand(() => RevertFiles(new[] { target }));

        void RefreshChangedFiles()
        {
            var version = ++_changedFilesVersion;
            if (_app is null)
            {
                ChangedFiles.Clear();
                return;
            }

            var app = _app;
            var files = app.Agent.Undo.ChangedFiles().Select(f => (File: f, Display: app.Context.Display(f.Target))).ToList();
            RunSafely(async () =>
            {
                var rows = await Task.Run(() => files.Select(f =>
                {
                    try
                    {
                        var diff = f.File.Diff(f.Display, maxLines: 0);
                        var status = !f.File.Exists ? "D" : f.File.Original is null ? "A" : diff.Added + diff.Removed == 0 ? "" : "M";
                        return (f.Display, f.File.Target, Status: status, diff.Added, diff.Removed);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return (f.Display, f.File.Target, Status: "?", Added: 0, Removed: 0);
                    }
                }).ToList());

                if (version != _changedFilesVersion) return;
                ChangedFiles.Clear();
                foreach (var row in rows)
                {
                    var display = row.Display;
                    ChangedFiles.Add(new ChangedFileEntry(display, row.Status, row.Added, row.Removed, new RelayCommand(() => ShowChanges(display, exact: true)), RevertCommand(row.Target)));
                }
            });
        }

        /// <summary>The home view's recent sessions; reading the saved sessions runs off the UI thread.</summary>
        void RefreshRecentSessions()
        {
            var version = ++_recentSessionsVersion;
            if (_app is null)
            {
                RecentSessions.Clear();
                return;
            }

            var store = _app.Store;
            var current = _app.Agent.Session.Id;
            RunSafely(async () =>
            {
                IReadOnlyList<SessionInfo> sessions;
                try
                {
                    sessions = await Task.Run(() => store.List(6));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    sessions = Array.Empty<SessionInfo>();
                }

                if (version != _recentSessionsVersion) return;
                RecentSessions.Clear();
                foreach (var s in sessions.Where(s => s.Id != current).Take(5))
                {
                    var id = s.Id;
                    RecentSessions.Add(new LinkEntry(Glyphs.Chat, s.Title.Length > 0 ? OneLine(s.Title, 70) : "(no request yet)", s.Updated.LocalDateTime.ToString("MM-dd HH:mm"), new RelayCommand(() => Resume(id))));
                }
            });
        }

        void RefreshRecentFolders()
        {
            RecentFolders.Clear();
            foreach (var folder in _settings.RecentFolders.Take(6))
            {
                var path = folder;
                RecentFolders.Add(new LinkEntry(Glyphs.Folder, Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path, path, new RelayCommand(() => RunSafely(() => OpenFolderAsync(path)))));
            }
        }

        // ---- helpers --------------------------------------------------------------------

        bool Ready()
        {
            if (_app is not null) return true;
            var problem = _root is null ? "Open a project folder first (ctrl+o)."
                : IsBusy ? "The project is still opening (MCP servers are starting). Wait a moment, or press Esc to stop."
                : _config is null ? "The settings could not be read. Fix them, then /reload."
                : "There is no session: /new starts one.";
            Feed.AddNotice(problem, NoticeLevel.Warning);
            return false;
        }

        /// <summary>Runs an action a key or a click started and nothing waits for: a failure shows in the conversation instead of being lost.</summary>
        public async void RunSafely(Func<Task> work)
        {
            try
            {
                await work();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Feed.AddNotice("Error: " + ex.Message, NoticeLevel.Error);
            }
        }

        /// <summary>Waits (without blocking the window) until nothing runs, at most <paramref name="max"/>.</summary>
        public async Task WaitIdleAsync(TimeSpan max)
        {
            var until = DateTime.UtcNow + max;
            while (IsBusy && DateTime.UtcNow < until) await Task.Delay(100);
        }

        bool BusyGuard()
        {
            if (!IsBusy) return false;
            Feed.AddNotice(BusyMessage, NoticeLevel.Warning);
            return true;
        }

        static string OneLine(string text, int max)
        {
            var line = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();
            return line.Length <= max ? line : line.Substring(0, max - 3) + "...";
        }

        public void Dispose()
        {
            _running?.Cancel();
            _mcpTimer.Stop();
            _app?.Dispose();
            _mcp?.Dispose();
        }
    }
}
