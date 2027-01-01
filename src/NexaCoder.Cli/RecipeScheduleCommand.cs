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
    internal static class RecipeScheduleCommand
    {
        public static async Task<int> RunAsync(CliOptions options)
        {
            bool isEvent = options.Arguments[0].Equals("run-event", StringComparison.OrdinalIgnoreCase);
            if (options.Arguments.Count != (isEvent ? 3 : 2) || options.Plan)
            {
                Console.Error.WriteLine("Use: nexacoder recipe run-due <schedule.json> or recipe run-event <schedule.json> <event> [-C <workspace>]. Explicit invocation creates internal receipts; not available in Plan mode.");
                return 1;
            }
            var root = CliHost.ResolveRoot(options);
            var config = NexaConfig.Load(root, options.ConfigPath, appConfigPath: AppHost.AppConfigPath, baseUrl: options.BaseUrl);
            foreach (var notice in config.Notices) Console.Error.WriteLine("Warning: " + notice);
            var context = new ToolContext
            {
                Root = root, Config = config,
                Permissions = new PermissionEngine(config.Permissions, null, false, config.DefaultPermissions, config.RequireOsIsolation, config.OwnerConfigPaths) { Root = root },
                Backups = new BackupStore(Path.Combine(Path.GetTempPath(), "nexacoder-schedule-" + Guid.NewGuid().ToString("N"))),
                Tracker = new FileTracker(), Walker = new FileWalker(root),
            };
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += stop;
            try
            {
                var result = await RecipeSchedule.RunAsync(options.Arguments[1], context,
                    isEvent ? options.Arguments[2] : null, cancel.Token);
                Console.WriteLine(result.ToJson());
                return result.Succeeded ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Schedule stopped. A pending receipt without a result must be reviewed; it will not be rerun automatically.");
                return 1;
            }
            finally { Console.CancelKeyPress -= stop; }
        }
    }
}
