using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;

namespace NexaCoder.Cli
{
    /// <summary>
    /// "nexacoder check": shows how the build and test tools will build this repository and runs them once,
    /// printing exactly what the agent would see. No LLM is needed, so it is the first thing to try on a new machine.
    /// </summary>
    internal static class CheckCommand
    {
        public static async Task<int> RunAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var config = CliHost.LoadConfig(options, root);
            if (config.RequireOsIsolation) { Console.Error.WriteLine(NexaCoder.Core.Permissions.PermissionEngine.IsolationUnavailableReason); return 1; }
            var ui = new ConsoleUi(showReasoning: false);
            var runner = new BuildRunner(root, config.Build, new FileWalker(root));

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            var job = await runner.PlanAsync(options.Test, options.Arguments.FirstOrDefault(), options.Filter, cts.Token);
            ui.WriteLine($"Repository: {root}", ConsoleColor.DarkGray);
            if (job.Target is { } target)
            {
                var kinds = target.Projects.Count == 0
                    ? "no projects found"
                    : $"{target.Projects.Count} project(s), {(target.AllSdkStyle ? "all SDK-style" : $"{target.Projects.Count(p => !p.IsSdkStyle)} old-style")}";
                ui.WriteLine($"Target:     {PathUtil.Relative(root, target.FullPath)} ({kinds})", ConsoleColor.DarkGray);
                var tests = target.TestProjects.Select(p => PathUtil.Relative(root, p.FullPath)).ToList();
                if (options.Test) ui.WriteLine("Tests:      " + (tests.Count == 0 ? "no test projects" : string.Join(", ", tests)), ConsoleColor.DarkGray);
            }

            if (job.Problem is not null)
            {
                ui.WriteLine(job.Problem, ConsoleColor.Red);
                return 1;
            }

            ui.WriteLine($"Tool:       {job.Tool} ({job.FileName})", ConsoleColor.DarkGray);
            ui.WriteLine($"Arguments:  {job.Arguments}", ConsoleColor.DarkGray);
            if (job.VsTestPath is not null) ui.WriteLine($"vstest:     {job.VsTestPath}", ConsoleColor.DarkGray);
            ui.WriteLine($"Running {job.Display} ...", ConsoleColor.Cyan);

            CheckReport report;
            try
            {
                report = await runner.RunAsync(job, Array.Empty<string>(), cts.Token);
            }
            catch (OperationCanceledException)
            {
                ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
                return 1;
            }
            catch (InvalidOperationException ex)
            {
                ui.WriteLine(ex.Message, ConsoleColor.Red);
                return 1;
            }

            ui.WriteLine("", null);
            var color = report.Outcome switch
            {
                CheckOutcome.Passed => ConsoleColor.Green,
                CheckOutcome.Failed => ConsoleColor.Red,
                _ => ConsoleColor.Yellow,
            };
            ui.WriteLine(report.Text, color);
            return report.Outcome == CheckOutcome.Passed ? 0 : 1;
        }
    }
}
