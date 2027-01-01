using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    internal static class RecipeTransformCommand
    {
        public static async Task<int> RunAsync(CliOptions options, bool preview)
        {
            if (options.Arguments.Count != 2 || (!preview && options.Plan))
            {
                Console.Error.WriteLine("Usage: nexacoder recipe preview|run <manifest.json> [--root <dir>] [--config <file>] [-y]. Use preview for Plan mode.");
                return 1;
            }
            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cts.Cancel(); };
            Console.CancelKeyPress += handler;
            SessionTableTransformReceipt? receipt = null;
            try
            {
                var root = CliHost.ResolveRoot(options);
                var config = NexaConfig.Load(root, options.ConfigPath, appConfigPath: AppHost.AppConfigPath, baseUrl: options.BaseUrl);
                foreach (var notice in config.Notices) Console.Error.WriteLine(notice);
                if (options.Yes) config.AutoApprove = true;
                var ui = new ConsoleUi(showReasoning: false);
                var session = new AgentSession();
                // Constructing a backup store does not create directories. The durable receipt creates state only before a real write.
                var backups = preview ? Path.Combine(Path.GetTempPath(), "nexacoder-recipe-preview-" + session.Id)
                    : Path.Combine(root, StateDirectory.Name, "backups", session.Id);
                if (!preview && !PathUtil.IsUnder(root, backups)) throw new IOException("Unsafe recipe backup path.");
                var context = new ToolContext
                {
                    Root = root, Config = config,
                    Permissions = new PermissionEngine(config.Permissions, ui, config.AutoApprove, config.DefaultPermissions, config.RequireOsIsolation, config.OwnerConfigPaths)
                    { Root = root, Saved = new SavedApprovals(root, config.ApprovalsFile) },
                    Tracker = new FileTracker(), Backups = new BackupStore(backups), Walker = new FileWalker(root)
                };
                if (!preview) receipt = new SessionTableTransformReceipt(context, session);
                var result = await TableTransformRecipe.RunAsync(options.Arguments[1], context, preview, cts.Token, receipt);
                Console.WriteLine(JsonSerializer.Serialize(result));
                return result.Passed ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Cancelled. If a recipe receipt exists, review its outcome before continuing.");
                return 1;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException)
            {
                Console.Error.WriteLine("Recipe stopped: " + ex.Message);
                return 1;
            }
            finally
            {
                if (receipt?.Started == true) Console.Error.WriteLine("Session: " + receipt.SessionId);
                Console.CancelKeyPress -= handler;
            }
        }
    }
}
