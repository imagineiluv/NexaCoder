using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Cli
{
    /// <summary>
    /// "nexacoder projects" and "nexacoder refs": show how NexaCoder compiles the repository for find_references, and
    /// run it directly. No LLM is needed; use them to see why a reference is missing on a new machine.
    /// </summary>
    internal static class CodeCommands
    {
        public static async Task<int> ProjectsAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var config = CliHost.LoadConfig(options, root);
            var ui = new ConsoleUi(showReasoning: false);
            using var cts = CancelOnCtrlC();
            var workspace = new SemanticWorkspace { MaxFileBytes = config.Limits.MaxFileBytes };
            ui.WriteLine($"Repository: {root}", ConsoleColor.DarkGray);
            try
            {
                return await workspace.UseAsync(root, new FileWalker(root), snapshot =>
                {
                    int failed = 0;
                    foreach (var p in snapshot.Projects)
                    {
                        var watch = Stopwatch.StartNew();
                        var compilation = snapshot.Compile(p);
                        var errors = compilation.GetDiagnostics(snapshot.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                        var style = p.SdkStyle ? "SDK" : "classic";
                        var name = PathUtil.IsUnder(root, p.Path) ? PathUtil.Relative(root, p.Path) : p.Name;
                        ui.WriteLine(
                            $"{name}  ({p.TargetFramework}, {style}): {p.SourceFiles.Count} files, {p.References.Count} assemblies, " +
                            $"{p.ProjectReferences.Count} project references, {errors.Count} compile errors, {watch.ElapsedMilliseconds:N0} ms",
                            errors.Count == 0 && p.Problems.Count == 0 ? ConsoleColor.Green : ConsoleColor.Yellow);
                        foreach (var problem in p.Problems) ui.WriteLine("  ! " + problem, ConsoleColor.Yellow);
                        foreach (var error in errors.Take(3))
                        {
                            var span = error.Location.GetLineSpan();
                            var where = span.Path.Length > 0 && PathUtil.IsUnder(root, span.Path) ? $"{PathUtil.Relative(root, span.Path)}({span.StartLinePosition.Line + 1}): " : "";
                            ui.WriteLine($"  {where}{error.Id} {error.GetMessage()}", ConsoleColor.DarkGray);
                        }

                        if (errors.Count > 0 || p.Problems.Count > 0) failed++;
                    }

                    ui.WriteLine(
                        failed == 0
                            ? "All projects compile in memory: find_references sees every reference."
                            : "Compile errors here mean some names do not resolve, so find_references can miss uses in those places. " +
                              "Build the solution once (restore), and install the targeting packs it needs.",
                        ConsoleColor.DarkGray);
                    return failed == 0 ? 0 : 1;
                }, cts.Token);
            }
            catch (OperationCanceledException)
            {
                ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
                return 1;
            }
        }

        public static async Task<int> RefsAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var config = CliHost.LoadConfig(options, root);
            var ui = new ConsoleUi(showReasoning: false);
            var target = string.Join(" ", options.Arguments).Trim();
            if (target.Length == 0)
            {
                ui.WriteLine("Usage: nexacoder refs <name>   or   nexacoder refs <file>:<line>[:<column>] [<name>]", ConsoleColor.Yellow);
                return 2;
            }

            var args = new JsonObject();
            var parts = target.Split(' ');
            var location = parts[0].Split(':');
            // "src\A.cs:12" or "C:\repo\A.cs:12:5": the last one or two parts are numbers.
            int numbers = location.Reverse().TakeWhile(x => int.TryParse(x, out _)).Count();
            if (numbers > 0 && numbers <= 2 && location.Length > numbers)
            {
                var file = string.Join(":", location.Take(location.Length - numbers));
                args["path"] = file;
                args["line"] = int.Parse(location[location.Length - numbers]);
                if (numbers == 2) args["column"] = int.Parse(location[location.Length - 1]);
                if (parts.Length > 1) args["name"] = string.Join(" ", parts.Skip(1));
            }
            else
            {
                args["name"] = target;
            }

            using var cts = CancelOnCtrlC();
            var context = new ToolContext
            {
                Root = root,
                Config = config,
                Permissions = new PermissionEngine(config.Permissions, ui, config.AutoApprove, config.DefaultPermissions),
                Tracker = new FileTracker(),
                Backups = new BackupStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexacoder-refs")),
                Walker = new FileWalker(root),
            };
            var watch = Stopwatch.StartNew();
            try
            {
                var result = await new FindReferencesTool(new SemanticWorkspace()).ExecuteAsync(new ToolArgs(args), context, cts.Token);
                ui.WriteLine(result.Output, result.IsError ? ConsoleColor.Red : (ConsoleColor?)null);
                ui.WriteLine($"({watch.Elapsed.TotalSeconds:0.0} s)", ConsoleColor.DarkGray);
                return result.IsError ? 1 : 0;
            }
            catch (OperationCanceledException)
            {
                ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
                return 1;
            }
        }

        static CancellationTokenSource CancelOnCtrlC()
        {
            var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            return cts;
        }
    }
}
