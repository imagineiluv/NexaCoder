using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    /// <summary>Explicit model-free local recipe check. Nothing starts an agent or an MCP provider.</summary>
    internal static class RecipeCommand
    {
        public static async Task<int> RunAsync(CliOptions options)
        {
            if (options.Arguments.Count > 0 && (options.Arguments[0].Equals("run-due", StringComparison.OrdinalIgnoreCase) || options.Arguments[0].Equals("run-event", StringComparison.OrdinalIgnoreCase)))
                return await RecipeScheduleCommand.RunAsync(options);
            if (options.Arguments.Count == 2 && options.Arguments[0].Equals("run", StringComparison.OrdinalIgnoreCase))
                return await RecipeTransformCommand.RunAsync(options, preview: false);
            if (options.Arguments.Count == 2 && options.Arguments[0].Equals("preview", StringComparison.OrdinalIgnoreCase))
                return await RecipeTransformCommand.RunAsync(options, preview: true);
            if (options.Arguments.Count != 2 || !options.Arguments[0].Equals("check", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Use: nexacoder recipe check|preview|run <relative recipe.json> [-C <workspace>]");
            var root = CliHost.ResolveRoot(options);
            // The ordinary CLI loader creates a template on first run. The verifier must not write even that file.
            var config = NexaConfig.Load(root, options.ConfigPath, appConfigPath: AppHost.AppConfigPath, baseUrl: options.BaseUrl);
            foreach (var notice in config.Notices) Console.Error.WriteLine("Warning: " + notice);
            var context = new ToolContext
            {
                Root = root, Config = config,
                // No prompt and no saved approvals in this model-free read-only command:
                // an Ask or Deny result fails closed, rather than broadening the caller's authority.
                Permissions = new PermissionEngine(config.Permissions, null, false, config.DefaultPermissions, config.RequireOsIsolation, config.OwnerConfigPaths) { Root = root },
                Backups = new BackupStore(Path.Combine(Path.GetTempPath(), "nexacoder-recipe-" + Guid.NewGuid().ToString("N"))),
                Tracker = new FileTracker(), Walker = new FileWalker(root),
            };
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += stop;
            try
            {
                var result = await ExecutableRecipe.RunAsync(options.Arguments[1], context, cancel.Token);
                Console.WriteLine(result.ToJson());
                return result.Passed ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Recipe check stopped.");
                return 1;
            }
            finally { Console.CancelKeyPress -= stop; }
        }
    }
}
