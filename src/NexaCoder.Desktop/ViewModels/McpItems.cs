using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>A tool of an MCP server, as its list shows it.</summary>
    public sealed class McpToolEntry
    {
        public McpToolEntry(string name, string description, bool isReadOnly)
        {
            Name = name;
            Description = description;
            IsReadOnly = isReadOnly;
        }

        public string Name { get; }

        /// <summary>The first line of what the server says about it.</summary>
        public string Description { get; }

        public bool IsReadOnly { get; }
    }

    /// <summary>An MCP server in the sidebar and in what /mcp shows; it is kept current while the server starts, stops or fails.</summary>
    public sealed class McpEntry : ObservableObject
    {
        readonly McpServerConnection? _server;
        string _state = "";
        string _detail = "";
        string _title = "";
        bool _connected, _problem, _starting, _showTools;
        IReadOnlyList<McpToolEntry> _tools = Array.Empty<McpToolEntry>();

        /// <param name="start">Starts the server, or starts it anew.</param>
        public McpEntry(McpServerConnection server, Action<McpEntry> start, Action<McpEntry> stop, Action<McpEntry>? edit = null)
        {
            _server = server;
            Name = server.Name;
            Command = server.Describe();
            var known = server.Options.BuiltIn;
            Target = known?.SettingsFile is { } path ? $"{known.SettingsSource ?? "settings"}: {path}" : "";
            StartCommand = new RelayCommand(() => start(this), () => CanStart);
            RestartCommand = new RelayCommand(() => start(this), () => CanStop);
            StopCommand = new RelayCommand(() => stop(this), () => CanStop);
            ToggleToolsCommand = new RelayCommand(() => ShowTools = !ShowTools);
            EditSettingsCommand = new RelayCommand(() => edit?.Invoke(this), () => edit is not null);
            Refresh();
        }

        /// <summary>A display-only built-in that is not registered. Its buttons never start or stop anything.</summary>
        internal McpEntry(string name, string state, string detail, Action<McpEntry>? edit = null)
        {
            Name = name;
            Command = Target = "";
            State = state;
            Detail = detail;
            StartCommand = RestartCommand = StopCommand = ToggleToolsCommand = new RelayCommand(() => { }, () => false);
            EditSettingsCommand = new RelayCommand(() => edit?.Invoke(this), () => edit is not null);
        }

        public McpServerConnection? Server => _server;

        public string Name { get; }

        /// <summary>What it runs, or its address.</summary>
        public string Command { get; }
        public string Target { get; }

        /// <summary>"NexaEmulator 0.6.1 · PLC emulator"; empty when nothing is known before it runs.</summary>
        public string Title { get => _title; private set => Set(ref _title, value); }

        /// <summary>"connected", "starts when needed", "failed"...</summary>
        public string State
        {
            get => _state;
            private set { if (Set(ref _state, value)) OnPropertyChanged(nameof(SidebarState)); }
        }
        public string SidebarState => State switch
        {
            "starts when needed" => "ready (on demand)",
            "ended, starts again when it is called" => "disconnected",
            "off in the settings" => "disabled",
            _ => State
        };

        /// <summary>The number of tools, or why it does not run.</summary>
        public string Detail { get => _detail; private set => Set(ref _detail, value); }

        public bool IsConnected { get => _connected; private set => Set(ref _connected, value); }
        public bool IsProblem { get => _problem; private set => Set(ref _problem, value); }
        public bool IsStarting { get => _starting; private set => Set(ref _starting, value); }

        /// <summary>A registered server this PC cannot start.</summary>
        public bool IsMissing => _server?.State == McpServerState.Missing;
        internal bool NeedsRefresh => _server is not null && State != _server.StateText;

        public IReadOnlyList<McpToolEntry> Tools
        {
            get => _tools;
            private set
            {
                if (Set(ref _tools, value)) OnPropertyChanged(nameof(ToolsText));
            }
        }

        public string ToolsText => _tools.Count == 0 ? "" : Count(_tools.Count) + (ShowTools ? "  hide" : "  show");

        public bool ShowTools
        {
            get => _showTools;
            set
            {
                if (Set(ref _showTools, value)) OnPropertyChanged(nameof(ToolsText));
            }
        }

        public bool CanStart => _server is { } server && server.State is not (McpServerState.Connected or McpServerState.Starting or McpServerState.Missing);
        // An ended connection still needs a Stop option to prevent on-demand restart.
        public bool CanStop => _server?.State == McpServerState.Connected;

        public ICommand StartCommand { get; }
        public ICommand RestartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ToggleToolsCommand { get; }
        public ICommand EditSettingsCommand { get; }

        /// <summary>Reads the server's state again.</summary>
        public void Refresh()
        {
            if (_server is null) return;
            var state = _server.State;
            State = _server.StateText;
            Title = _server.ServerInfo is { } info ? info + (_server.Options.BuiltIn is { } known ? " · " + known.Purpose : "")
                : _server.Options.BuiltIn is { } builtIn ? builtIn.Title + " · " + builtIn.Purpose : "";
            IsConnected = state == McpServerState.Connected && _server.IsConnected;
            IsStarting = state == McpServerState.Starting;
            IsProblem = state is McpServerState.Failed or McpServerState.NotApproved or McpServerState.Missing ||
                state == McpServerState.Connected && !IsConnected;
            if (IsConnected)
            {
                if (_tools.Count != _server.Tools.Count || !_tools.Select(t => t.Name).SequenceEqual(_server.Tools.Select(t => t.Name)))
                {
                    Tools = _server.Tools.Select(t => new McpToolEntry(t.Name, FirstLine(t.Description.Trim().Length > 0 ? t.Description : t.Title ?? ""), t.ReadOnlyHint)).ToList();
                }
            }
            else if (_tools.Count > 0) Tools = Array.Empty<McpToolEntry>();

            Detail = IsConnected ? Count(_tools.Count) + (_server.AuthoringStatus.Length > 0 ? " · " + _server.AuthoringStatus : "") + (_server.ContextStatus.Length > 0 ? " | " + _server.ContextStatus : "") : _server.Problem ?? "";
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(CanStop));
        }

        static string Count(int tools) => $"{tools} tool{(tools == 1 ? "" : "s")}";

        static string FirstLine(string text) => text.Trim().Split('\n')[0].Trim();
    }

    /// <summary>What /mcp shows: every server with its state, its tools, and buttons to start and stop it. It stays current.</summary>
    public sealed class McpStatusItem : ChatItem
    {
        public McpStatusItem(ObservableCollection<McpEntry> servers, ICommand settings, ICommand reload)
        {
            Servers = servers;
            SettingsCommand = settings;
            ReloadCommand = reload;
            servers.CollectionChanged += (_, _) => Refresh();
        }

        public ObservableCollection<McpEntry> Servers { get; }

        public ICommand SettingsCommand { get; }
        public ICommand ReloadCommand { get; }

        /// <summary>"1 connected, 1 starts when needed".</summary>
        public string Summary => Servers.Count == 0 ? "none" : string.Join(", ", Servers.GroupBy(s => s.State).Select(g => $"{g.Count()} {g.Key}"));

        /// <summary>How to use it, or how to add a server.</summary>
        public string Hint => Servers.Count == 0
            ? "An MCP server gives the agent more tools: an issue tracker, a document search, a database. Add one under \"mcpServers\" in nexacoder.json (nexacoder.example.json shows how), then reload."
            : "The agent uses these tools by itself when a request needs them; calls that change something ask first. /mcp restart <name> does the same as the buttons. More servers: \"mcpServers\" in nexacoder.json. " + McpContextCommand.Help;

        public void Refresh()
        {
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(Hint));
        }
    }
}
