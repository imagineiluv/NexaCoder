using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>The MCP servers: starting them with the project, and /mcp.</summary>
    public sealed partial class MainViewModel
    {
        McpManager? _mcp;

        /// <summary>Every server, as /mcp shows them.</summary>
        readonly ObservableCollection<McpEntry> _mcpEntries = new();

        McpStatusItem? _mcpStatus;

        /// <summary>The servers of the sidebar: without those there is no program for.</summary>
        public ObservableCollection<McpEntry> McpServers { get; } = new();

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
            if (!ReferenceEquals(config, _config) || config.McpServers.Count == 0) return;
            var manager = new McpManager(config, root);
            _mcp = manager;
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
            _mcpEntries.Clear();
            McpServers.Clear();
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

        void RefreshMcp()
        {
            var servers = _mcp?.Servers ?? Array.Empty<McpServerConnection>();
            if (!_mcpEntries.Select(e => e.Server).SequenceEqual(servers))
            {
                _mcpEntries.Clear();
                foreach (var server in servers) _mcpEntries.Add(new McpEntry(server, StartServer, StopServer));
            }

            foreach (var entry in _mcpEntries) entry.Refresh();
            var shown = _mcpEntries.Where(e => !e.IsMissing).ToList();
            if (!McpServers.SequenceEqual(shown))
            {
                McpServers.Clear();
                foreach (var entry in shown) McpServers.Add(entry);
            }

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

        void StartServer(McpEntry entry) => RunSafely(() => StartServerAsync(entry));

        void StopServer(McpEntry entry) => RunSafely(() => StopServerAsync(entry));

        /// <summary>Also while the agent works: a call of a server that starts anew waits for it.</summary>
        async Task StartServerAsync(McpEntry entry)
        {
            if (_mcp is not { } mcp || !mcp.Servers.Contains(entry.Server)) return;
            await Task.Run(() => mcp.StartServerAsync(entry.Server, CancellationToken.None));
            RefreshMcp();
        }

        async Task StopServerAsync(McpEntry entry)
        {
            if (_mcp is not { } mcp || !mcp.Servers.Contains(entry.Server)) return;
            await Task.Run(() => mcp.StopServerAsync(entry.Server));
            RefreshMcp();
        }
    }
}
