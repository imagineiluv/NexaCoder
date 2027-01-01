using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Cli
{
    /// <summary>Starting the configured MCP servers for a run, "/mcp", and "nexacoder mcp" (connect and list, no LLM).</summary>
    internal static class McpCommands
    {
        /// <summary>Starts the servers and prints one line per problem; null when none is configured.</summary>
        public static async Task<McpManager?> StartAsync(NexaConfig config, string root, ConsoleUi ui, CancellationToken cancellationToken)
        {
            BuiltInMcpRegistry.AddTo(config, root);
            if (config.McpServers.Count == 0) return null;
            var manager = new McpManager(config, root);
            int enabled = manager.Servers.Count(s => s.State == McpServerState.Starting);
            // Keep the approval prompt available even when every built-in waits for a request.

            if (enabled > 0) ui.WriteLine($"Starting {enabled} MCP server{(enabled == 1 ? "" : "s")}...", ConsoleColor.DarkGray);
            try
            {
                await manager.StartAsync(ui, cancellationToken);
            }
            catch
            {
                manager.Dispose();
                throw;
            }

            var connected = manager.Servers.Where(s => s.State == McpServerState.Connected).ToList();
            if (connected.Count > 0)
            {
                ui.WriteLine("MCP: " + string.Join(", ", connected.Select(s => $"{s.Name} ({s.Tools.Count} tool{(s.Tools.Count == 1 ? "" : "s")})")), ConsoleColor.DarkGray);
            }

            foreach (var server in manager.Servers.Where(s => s.State is McpServerState.Failed or McpServerState.NotApproved))
            {
                ui.WriteLine($"MCP server {server.Name} is not available: {server.Problem}", ConsoleColor.Yellow);
            }

            return manager;
        }

        /// <summary>"/mcp", "/mcp start plc", "/mcp stop plc", "/mcp restart plc".</summary>
        public static async Task RunCommandAsync(McpManager? manager, ConsoleUi ui, string argument, CancellationToken cancellationToken)
        {
            var words = argument.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                PrintStatus(manager, ui);
                return;
            }

            if (McpContextCommand.IsContextCommand(words[0].ToLowerInvariant()))
            {
                try
                {
                    if (Console.IsInputRedirected) throw new McpException("MCP previews require an interactive operator.");
                    if (manager == null) throw new McpException("No MCP servers configured.");
                    ui.WriteLine(await manager.PreviewContextAsync(McpContextCommand.Parse(argument), cancellationToken), ConsoleColor.Gray);
                }
                catch (McpException ex) { ui.WriteLine("MCP preview: " + ex.Message, ConsoleColor.Yellow); }
                return;
            }

            var server = words.Length == 2 ? manager?.Find(words[1]) : null;
            if (server is null || words[0].ToLowerInvariant() is not ("start" or "stop" or "restart"))
            {
                ui.WriteLine("/mcp shows the servers; /mcp start|stop|restart <name> is for one of them" +
                             (manager is { Servers: { Count: > 0 } servers } ? ": " + string.Join(", ", servers.Select(s => s.Name)) : "") + ".", ConsoleColor.Yellow);
                return;
            }

            if (words[0].Equals("stop", StringComparison.OrdinalIgnoreCase)) await manager!.StopServerAsync(server);
            else await manager!.StartServerAsync(server, cancellationToken);
            PrintServer(manager, server, ui);
        }

        public static void PrintStatus(McpManager? manager, ConsoleUi ui)
        {
            if (manager is null || manager.Servers.Count == 0)
            {
                ui.WriteLine("No MCP servers are configured. Add them under \"mcpServers\" in nexacoder.json (see nexacoder.example.json).", ConsoleColor.DarkGray);
                return;
            }

            foreach (var server in manager.Servers) PrintServer(manager, server, ui);
            ui.WriteLine(McpContextCommand.Help, ConsoleColor.DarkGray);
            ui.WriteLine("Calls ask for approval unless a rule allows them, e.g. { \"action\": \"mcp\", \"path\": \"github/*\", \"effect\": \"allow\" }.", ConsoleColor.DarkGray);
        }

        static void PrintServer(McpManager manager, McpServerConnection server, ConsoleUi ui)
        {
            bool quiet = server.State is McpServerState.Disabled or McpServerState.Missing or McpServerState.Idle or McpServerState.Stopped;
            var color = server.State == McpServerState.Connected ? ConsoleColor.Green : quiet ? ConsoleColor.DarkGray : ConsoleColor.Yellow;
            var info = server.ServerInfo ?? (server.Options.BuiltIn is { } known ? $"{known.Title}, {known.Purpose}" : null);
            ui.WriteLine($"{server.Name}: {server.StateText}{(info is null ? "" : $" ({info})")}  {server.Describe()}".TrimEnd(), color);
            if (server.ContextStatus.Length > 0) ui.WriteLine("  " + server.ContextStatus, ConsoleColor.DarkGray);
            if (server.AuthoringStatus.Length > 0) ui.WriteLine("  " + server.AuthoringStatus, ConsoleColor.DarkGray);
            if (server.Problem is { } problem) ui.WriteLine("  " + problem, quiet ? ConsoleColor.DarkGray : ConsoleColor.Yellow);

            foreach (var tool in manager.Tools.OfType<McpTool>().Where(t => t.ServerName == server.Name))
            {
                var description = tool.Description.Substring(tool.Description.IndexOf(']') + 1).Trim();
                var firstLine = description.Split('\n')[0].Trim();
                if (firstLine.Length > 90) firstLine = firstLine.Substring(0, 87) + "...";
                ui.WriteLine($"  {tool.Name}{(tool.IsReadOnly ? " [read-only]" : "")}: {firstLine}", ConsoleColor.DarkGray);
            }
        }

        /// <summary>nexacoder mcp: start every configured server, list its tools, and stop again.</summary>
        public static async Task<int> RunAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var config = CliHost.LoadConfig(options, root);
            var ui = new ConsoleUi(showReasoning: false);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            try
            {
                using var manager = await StartAsync(config, root, ui, cts.Token);

                // Those that wait for a request too: this is to see whether they work.
                foreach (var server in manager?.Servers.Where(s => s.State == McpServerState.Idle).ToList() ?? new()) await manager!.StartServerAsync(server, cts.Token);
                PrintStatus(manager, ui);
                return manager is null || manager.Servers.All(s => s.State is McpServerState.Connected or McpServerState.Disabled or McpServerState.Missing) ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
                return 1;
            }
        }
    }
}
