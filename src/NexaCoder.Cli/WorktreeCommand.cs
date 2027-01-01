using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    /// <summary>Operator-only Git coordination; no model, MCP provider, or agent is started.</summary>
    internal static class WorktreeCommand
    {
        public static async Task<int> RunAsync(CliOptions options)
        {
            bool create = options.Arguments.Count == 2 && options.Arguments[0].Equals("create", StringComparison.OrdinalIgnoreCase);
            bool status = options.Arguments.Count == 2 && options.Arguments[0].Equals("status", StringComparison.OrdinalIgnoreCase);
            if ((!create && !status) || (create && options.Plan) || options.Continue || options.SessionId is not null)
            {
                Console.Error.WriteLine("Usage: nexacoder worktree create|status <task-id> [-C <primary-git-root>]. Create needs explicit approval (not Plan mode).");
                return 2;
            }

            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelled = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancelled;
            try
            {
                var root = CliHost.ResolveRoot(options);
                var config = NexaConfig.Load(root, options.ConfigPath, appConfigPath: AppHost.AppConfigPath, baseUrl: options.BaseUrl);
                foreach (var notice in config.Notices) Console.Error.WriteLine("Warning: " + notice);
                // All Git invocations also check command policy. -y cannot authorize this fresh operator action.
                if (config.RequireOsIsolation) { Console.Error.WriteLine(PermissionEngine.IsolationUnavailableReason); return 1; }
                var permissions = new PermissionEngine(config.Permissions, new ConsoleUi(showReasoning: false), false, config.DefaultPermissions, config.RequireOsIsolation, config.OwnerConfigPaths) { Root = root };
                var report = create
                    ? await OwnedWorktreeCoordinator.CreateAsync(root, options.Arguments[1], permissions, stop.Token)
                    : await OwnedWorktreeCoordinator.StatusAsync(root, options.Arguments[1], permissions, stop.Token);
                Console.WriteLine(JsonSerializer.Serialize(report, NexaConfig.JsonOptions));
                return report.State == "ready" ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Worktree operation stopped. If an intent was saved, inspect worktree status before doing anything else. No automatic cleanup.");
                return 1;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                Console.Error.WriteLine("Worktree operation stopped: " + ex.Message);
                return 1;
            }
            finally { Console.CancelKeyPress -= cancelled; }
        }
    }
}
