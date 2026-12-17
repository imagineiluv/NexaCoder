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
            if (config.McpServers.Count == 0) return null;
            var manager = new McpManager(config, root);
            int enabled = manager.Servers.Count(s => s.State != McpServerState.Disabled);
            if (enabled == 0) return manager;

            ui.WriteLine($"Starting {enabled} MCP server{(enabled == 1 ? "" : "s")}...", ConsoleColor.DarkGray);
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

        public static void PrintStatus(McpManager? manager, ConsoleUi ui)
        {
            if (manager is null || manager.Servers.Count == 0)
            {
                ui.WriteLine("No MCP servers are configured. Add them under \"mcpServers\" in nexacoder.json (see nexacoder.example.json).", ConsoleColor.DarkGray);
                return;
            }

            foreach (var server in manager.Servers)
            {
                var color = server.State switch
                {
                    McpServerState.Connected => ConsoleColor.Green,
                    McpServerState.Disabled => ConsoleColor.DarkGray,
                    _ => ConsoleColor.Yellow,
                };
                var info = server.ServerInfo is { } i ? $" ({i})" : "";
                ui.WriteLine($"{server.Name}: {server.State.ToString().ToLowerInvariant()}{info}  {server.Describe()}", color);
                if (server.Problem is { } problem) ui.WriteLine("  " + problem, ConsoleColor.Yellow);

                foreach (var tool in manager.Tools.OfType<McpTool>().Where(t => t.ServerName == server.Name))
                {
                    var description = tool.Description.Substring(tool.Description.IndexOf(']') + 1).Trim();
                    var firstLine = description.Split('\n')[0].Trim();
                    if (firstLine.Length > 90) firstLine = firstLine.Substring(0, 87) + "...";
                    ui.WriteLine($"  {tool.Name}{(tool.IsReadOnly ? " [read-only]" : "")}: {firstLine}", ConsoleColor.DarkGray);
                }
            }

            ui.WriteLine("Calls ask for approval unless a rule allows them, e.g. { \"action\": \"mcp\", \"path\": \"github/*\", \"effect\": \"allow\" }.", ConsoleColor.DarkGray);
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
                PrintStatus(manager, ui);
                return manager is null || manager.Servers.All(s => s.State is McpServerState.Connected or McpServerState.Disabled) ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
                return 1;
            }
        }
    }
}
