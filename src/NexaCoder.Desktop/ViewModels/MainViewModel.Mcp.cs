using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using NexaCoder.Core.Config;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>The MCP servers: starting them with the project, and /mcp.</summary>
    public sealed partial class MainViewModel
    {
        McpManager? _mcp;

        internal McpServerConnection? PlcDebugServer
        {
            get
            {
                if (_config==null || _mcp==null) return null;
                var rules=new PermissionEngine(_config.Permissions,null,_config.AutoApprove,_config.DefaultPermissions, _config.RequireOsIsolation, _config.OwnerConfigPaths);
                var servers=_mcp.Servers.Where(s=>s.IsConnected && s.Options.Url==null &&
                    string.Equals(System.IO.Path.GetFileName(s.Options.Command),"NexaEmulator.Console.exe",StringComparison.OrdinalIgnoreCase) &&
                    s.Options.Args.Contains("--mcp") && s.Tools.Any(t=>t.Name=="emu_debug" && !t.ReadOnlyHint) &&
                    rules.Evaluate(PermissionEngine.McpStartAction,s.Name)!=PermissionEffect.Deny &&
                    rules.Evaluate(PermissionEngine.McpAction,s.Name+"/emu_debug")!=PermissionEffect.Deny).ToList();
                return servers.Count==1 ? servers[0] : null;
            }
        }

        internal bool GraphToolsAllowed(params string[] names)
        {
            if (_config == null) return false;
            var rules = new PermissionEngine(_config.Permissions,null,_config.AutoApprove,_config.DefaultPermissions, _config.RequireOsIsolation, _config.OwnerConfigPaths);
            return rules.Evaluate(PermissionEngine.McpStartAction,BuiltInMcpRegistry.TestBench) != PermissionEffect.Deny &&
                names.All(n => rules.Evaluate(PermissionEngine.McpAction,BuiltInMcpRegistry.TestBench + "/" + n) != PermissionEffect.Deny);
        }

        internal McpServerConnection? ScenarioServer => _mcp?.Servers.FirstOrDefault(s =>
            s.Name == BuiltInMcpRegistry.TestBench && s.Options.Enabled && s.Options.BuiltIn != null &&
            s.Options.Url == null && !string.IsNullOrEmpty(s.Options.Command));

        /// <summary>Every server, as /mcp shows them.</summary>
        readonly ObservableCollection<McpEntry> _mcpEntries = new();

        McpStatusItem? _mcpStatus;
        bool _mcpSettingsPending;

        // Status-only rows never enter McpManager or become callable tools.
        readonly List<McpEntry> _mcpPlaceholders = new();
        readonly DispatcherTimer _mcpTimer = new() { Interval = TimeSpan.FromSeconds(2) };

        /// <summary>All registered servers and display-only built-in availability in the sidebar.</summary>
        public ObservableCollection<McpEntry> McpServers { get; } = new();
        public string McpSidebarSummary => McpServers.Count == 0 ? (_root is null ? "Open a project to check MCP servers" : "No MCP status yet. Check settings or reload.") :
            $"{McpServers.Count(e => e.IsConnected)} connected / {McpServers.Count} shown" + (_mcpSettingsPending ? " — saved settings pending reload" : "");
        public ICommand McpDetailsCommand => new RelayCommand(() => RunSafely(() => RunMcpCommandAsync("")), () => HasFolder);

        /// <summary>Where the simulators are looked for from (SimulatorServers); null: NexaCoder's own folder.</summary>
        public string? ProgramFolder { get; set; }

        async Task StartMcpAsync(string root, NexaConfig config)
        {
            // Looks through folders.
            await RunTaskAsync("Opening the folder", _ =>
            {
                BuiltInMcpRegistry.AddTo(config, root, ProgramFolder);
                return Task.FromResult(true);
            });
            if (!ReferenceEquals(config, _config)) return;
            UpdateMcpPlaceholders(config);
            if (config.McpServers.Count == 0) { RefreshMcp(); return; }
            var manager = new McpManager(config, root);
            _mcp = manager;
            _mcpTimer.Start();
            manager.Changed += () => _post(() =>
            {
                if (ReferenceEquals(manager, _mcp)) RefreshMcp();
            });
            RefreshMcp();
            int starting = manager.Servers.Count(s => s.State == McpServerState.Starting);
            var (_, _, error) = await RunTaskAsync(starting == 0 ? "Opening the folder" : $"Starting {starting} MCP server{(starting == 1 ? "" : "s")}", async ct =>
            {
                await manager.StartAsync(_observer, ct).ConfigureAwait(false);
                return true;
            });
            if (error is not null) Feed.AddNotice("MCP: " + error.Message, NoticeLevel.Error);
            foreach (var server in manager.Servers.Where(s => s.State is McpServerState.Failed or McpServerState.NotApproved))
            {
                Feed.AddNotice($"MCP server {server.Name} is not available: {server.Problem}\n/mcp shows its state and starts it again.", NoticeLevel.Warning);
            }

            RefreshMcp();
        }

        void StopMcp()
        {
            var mcp = _mcp;
            _mcp = null;
            _mcpSettingsPending = false;
            _mcpTimer.Stop();
            _mcpEntries.Clear();
            _mcpPlaceholders.Clear();
            McpServers.Clear();
            OnPropertyChanged(nameof(McpSidebarSummary));
            if (mcp is null) return;

            // Stopping servers can take seconds each: not on the UI thread.
            Task.Run(() =>
            {
                try
                {
                    mcp.Dispose();
                }
                catch (Exception)
                {
                    // Best effort: the processes end with the program anyway.
                }
            });
        }

        void UpdateMcpPlaceholders(NexaConfig config)
        {
            _mcpPlaceholders.Clear();
            foreach (var name in new[] { BuiltInMcpRegistry.Svn, SimulatorServers.Plc, SimulatorServers.Secs, BuiltInMcpRegistry.TestBench })
            {
                var actual = BuiltInMcpRegistry.FindConfiguredName(config, name);
                if (actual is not null) continue; // an explicit alias is already shown under its real name
                var enabled = name == BuiltInMcpRegistry.Svn ? config.Svn?.Enabled == true : name == BuiltInMcpRegistry.TestBench ? config.TestBench?.Enabled == true : config.Simulators.Enabled;
                _mcpPlaceholders.Add(enabled
                    ? new McpEntry(name, name == BuiltInMcpRegistry.TestBench ? "not installed" : "not applicable", name == BuiltInMcpRegistry.Svn ? "Open the SVN working-copy root (with .svn/wc.db)." : name == BuiltInMcpRegistry.TestBench ? "Install a MCP-enabled NexaTestBench package or choose its CLI in Settings." : "No server registered for this project. Reload to check again.", OpenMcpSettings)
                    : new McpEntry(name, "off in the settings", name == BuiltInMcpRegistry.Svn ? "svn.enabled is false." : name == BuiltInMcpRegistry.TestBench ? "testBench.enabled is false." : "simulators.enabled is false.", OpenMcpSettings));
            }
        }

        internal void RefreshMcpTransportStatus()
        {
            if (_mcpEntries.Any(e => e.NeedsRefresh)) RefreshMcp();
        }

        void RefreshMcp()
        {
            var servers = _mcp?.Servers ?? Array.Empty<McpServerConnection>();
            if (!_mcpEntries.Select(e => e.Server).SequenceEqual(servers))
            {
                _mcpEntries.Clear();
                foreach (var server in servers) _mcpEntries.Add(new McpEntry(server, StartServer, StopServer, OpenMcpSettings));
            }

            foreach (var entry in _mcpEntries) entry.Refresh();
            var shown = _mcpEntries.Concat(_mcpPlaceholders).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (!McpServers.SequenceEqual(shown))
            {
                McpServers.Clear();
                foreach (var entry in shown) McpServers.Add(entry);
            }

            OnPropertyChanged(nameof(McpSidebarSummary));
            foreach (var card in Feed.Items.OfType<McpStatusItem>()) card.Refresh();
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>"/mcp": the servers, their state and tools. "/mcp restart plc" (start, stop) does that to one first.</summary>
        async Task RunMcpCommandAsync(string argument)
        {
            if (_root is null || _config is null)
            {
                Ready(); // says what is missing
                return;
            }

            var words = argument.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var action = words.Length > 0 ? words[0].ToLowerInvariant() : "";
            if (McpContextCommand.IsContextCommand(action))
            {
                var manager=_mcp;
                if (manager == null) { Feed.AddNotice("No MCP servers configured.", NoticeLevel.Warning); return; }
                try
                {
                    var command=McpContextCommand.Parse(argument);
                    var (preview, cancelled, error)=await RunTaskAsync("MCP preview", ct=>manager.PreviewContextAsync(command,ct));
                    if (error != null) Feed.AddNotice(error is McpException ? "MCP preview: " + error.Message : "MCP preview failed.", NoticeLevel.Warning);
                    else if (!cancelled && preview != null && ReferenceEquals(manager,_mcp)) Feed.AddNotice(preview);
                }
                catch (McpException ex) { Feed.AddNotice("MCP preview: " + ex.Message, NoticeLevel.Warning); }
                return;
            }

            var entry = words.Length == 2 ? _mcpEntries.FirstOrDefault(e => e.Name.Equals(words[1], StringComparison.OrdinalIgnoreCase)) : null;
            if (words.Length > 0 && (entry is null || action is not ("start" or "stop" or "restart")))
            {
                Feed.AddNotice("/mcp shows the servers; /mcp start|stop|restart <name> is for one of them" +
                               (_mcpEntries.Count == 0 ? "." : ": " + string.Join(", ", _mcpEntries.Select(e => e.Name)) + "."), NoticeLevel.Warning);
                return;
            }

            RefreshMcp();
            Feed.AddMcpStatus(_mcpStatus ??= new McpStatusItem(_mcpEntries, SettingsCommand, ReloadCommand));
            if (entry is null) return;
            if (action == "stop") await StopServerAsync(entry);
            else await StartServerAsync(entry);
        }

        void OpenMcpSettings(McpEntry entry)
        {
            if (_root is not { } root || _config is null || BusyGuard() || !McpServers.Contains(entry)) return;
            try
            {
                var builtIn = entry.Server is null || entry.Server.Options.BuiltIn is not null;
                var window = new McpSettingsWindow(entry, root, project =>
                    McpSettingsEditor.Open(root, AppHost.AppConfigPath, entry.Name, builtIn, project), _mcpSettingsPending);
                if (System.Windows.Application.Current?.MainWindow is { IsLoaded: true } owner) window.Owner = owner;
                window.ShowDialog();
                if (window.Saved)
                {
                    _mcpSettingsPending = true;
                    OnPropertyChanged(nameof(McpSidebarSummary));
                    Feed.AddNotice("MCP settings saved. The live connection is unchanged until project reload.", NoticeLevel.Success);
                }
                if (window.ReloadRequested) RunSafely(ReloadAsync);
            }
            catch (Exception ex) { Feed.AddNotice("MCP settings: " + ex.Message, NoticeLevel.Error); }
        }

        void StartServer(McpEntry entry) => RunSafely(() => StartServerAsync(entry));

        void StopServer(McpEntry entry) => RunSafely(() => StopServerAsync(entry));

        /// <summary>Also while the agent works: a call of a server that starts anew waits for it.</summary>
        async Task StartServerAsync(McpEntry entry)
        {
            if (_mcp is not { } mcp || entry.Server is not { } server || !mcp.Servers.Contains(server)) return;
            await Task.Run(() => mcp.StartServerAsync(server, CancellationToken.None));
            RefreshMcp();
        }

        async Task StopServerAsync(McpEntry entry)
        {
            if (_mcp is not { } mcp || entry.Server is not { } server || !mcp.Servers.Contains(server)) return;
            await Task.Run(() => mcp.StopServerAsync(server));
            RefreshMcp();
        }
    }
}
