using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    internal static class Program
    {
        static async Task<int> Main(string[] args)
        {
            SetUpConsole();
            if (args.Length > 0 && args[0].Equals("svn-mcp", StringComparison.OrdinalIgnoreCase))
                return await SvnMcp.RunAsync(args.Skip(1).ToArray());
            CliOptions options;
            try
            {
                options = CliOptions.Parse(args);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }

            try
            {
                return options.Command switch
                {
                    "help" => Help(),
                    "version" => Version(),
                    "init" => Init(options),
                    "ping" => await Diagnostics.PingAsync(options),
                    "toolcheck" => await Diagnostics.ToolCheckAsync(options),
                    "imagecheck" => await Diagnostics.ImageCheckAsync(options),
                    "eval" => await EvalRunner.RunAsync(options),
                    "check" => await CheckCommand.RunAsync(options),
                    "recipe" => await RecipeCommand.RunAsync(options),
                    "sdk-stdio" => await NativeSdkCommand.RunAsync(options),
                    "worktree" => await WorktreeCommand.RunAsync(options),
                    "sessions" => ListSessions(options),
                    "projects" => await CodeCommands.ProjectsAsync(options),
                    "refs" => await CodeCommands.RefsAsync(options),
                    "flow" => await CodeCommands.FlowAsync(options),
                    "mcp" => await McpCommands.RunAsync(options),
                    "policy" => Policy(options),
                    "export-trajectories" => ExportCommand.Run(options),
                    "run" => await RunOnceAsync(options),
                    _ => await ChatAsync(options),
                };
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FileNotFoundException or JsonException)
            {
                Console.Error.WriteLine("Error: " + ex.Message);
                return 2;
            }
        }

        static int Help()
        {
            Console.WriteLine(CliOptions.Usage);
            return 0;
        }

        static int Version()
        {
            var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
            Console.WriteLine($"nexacoder {version.Split('+')[0]} ({System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription.Trim()})");
            return 0;
        }

        static int Policy(CliOptions options)
        {
            bool check = options.Prompt.Length > 0;
            var policy = check ? CompanyPolicy.LoadFile(Path.GetFullPath(options.Prompt)) : CompanyPolicy.Current;
            if (policy.Exists) Console.WriteLine(policy.Describe());
            else Console.WriteLine("There is no company policy on this PC: the settings decide.");
            if (check || !policy.Exists) Console.WriteLine("NexaCoder reads it from (.yaml and .yml too):\n  " + string.Join("\n  ", CompanyPolicy.Places));
            return 0;
        }

        static int Init(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var path = NexaConfig.ExistingFile(Path.Combine(root, NexaConfig.ProjectFileName));
            if (File.Exists(path))
            {
                Console.Error.WriteLine($"{path} already exists.");
                return 1;
            }

            File.WriteAllText(path, ConfigTemplate);
            Console.WriteLine($"Wrote {path}. Set llm.baseUrl, llm.model and llm.contextWindow, then run 'nexacoder ping'.");
            return 0;
        }

        static void SetUpConsole()
        {
            try
            {
                // UTF-8 without a BOM, so redirected output does not start with one.
                Console.OutputEncoding = new UTF8Encoding(false);

                // UTF-16 makes .NET Framework read the console with ReadConsoleW, so everything typed arrives intact
                // (with the default code page 949, characters outside it become '?').
                if (!Console.IsInputRedirected) Console.InputEncoding = Encoding.Unicode;
            }
            catch (IOException)
            {
                // No console attached (started by a service or another program): keep the defaults.
            }
        }

        /// <summary>Piped input: UTF-8, or the fallback code page (949 on Korean Windows) when it is not valid UTF-8.</summary>
        static async Task<string> ReadPipedInputAsync()
        {
            using var stdin = Console.OpenStandardInput();
            using var buffer = new MemoryStream();
            await stdin.CopyToAsync(buffer);
            var bytes = buffer.ToArray();
            var decoded = NexaCoder.Core.Files.TextFile.Decode(bytes);
            int bom = decoded.Format.Bom ? decoded.Format.Encoding.GetPreamble().Length : 0;
            return decoded.Format.Encoding.GetString(bytes, bom, bytes.Length - bom);
        }

        internal static string PreparePrompt(ClipboardTables tables, string input) => tables.PreparePrompt(input);

        static async Task<int> RunOnceAsync(CliOptions options)
        {
            var prompt = options.UntrimmedPrompt;
            if (string.IsNullOrWhiteSpace(prompt) && Console.IsInputRedirected) prompt = await ReadPipedInputAsync();
            if (string.IsNullOrWhiteSpace(prompt)) throw new ArgumentException("run needs a task, e.g. nexacoder run \"add null checks to OrderService\"");
            if (prompt.Trim().Equals("/init", StringComparison.OrdinalIgnoreCase)) prompt = ProjectInstructions.InitRequest;

            if (options.Checks.Count > 0 && !options.Goal) throw new ArgumentException("--check goes with --goal.");
            if (options.Goal && options.Plan) throw new ArgumentException("--goal changes files: it does not go with --plan.");
            var goal = options.Goal ? GoalSpec.Create(prompt, options.Checks.Select(GoalChecks.Parse).ToList(), options.Persistent) : null;

            var root = CliHost.ResolveRoot(options);
            var config = CliHost.LoadConfig(options, root);
            if (options.Attempts > 0) config.Agent.Goal.Attempts = goal is null ? throw new ArgumentException("--attempts goes with --goal.") : options.Attempts;
            var resumeId = CliHost.ResumeId(options, root);
            var ui = new ConsoleUi(config.Agent.ShowReasoning);
            using var mcp = await McpCommands.StartAsync(config, root, ui, CancellationToken.None);
            using var app = AppHost.Create(root, config, ui, options.Plan ? AgentMode.Plan : (AgentMode?)null, resumeId, mcp);
            app.Subagents.Places.MayAsk = false; // often started by a script
            foreach (var notice in app.Notices) ui.WriteLine("Warning: " + notice, ConsoleColor.Yellow);
            if (app.Resumed is not null) PrintResumed(ui, app, brief: true);
            AddFolders(app, options, ui);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            if (goal is not null)
            {
                var state = await new GoalRunner(app.Agent, config.Agent.Goal).StartAsync(goal, ui, cts.Token);
                ui.EnsureNewLine();
                PrintGoal(ui, state);
                ui.WriteLine($"[session {app.Agent.Session.Id} (continue with -c)]", ConsoleColor.DarkGray);
                return state.Status == GoalStatus.Done ? 0 : 1;
            }

            using var budget = new OrdinaryRunBudget(config.Agent.RequestTimeoutSeconds, cts.Token);
            using var progress = ui.BeginOrdinaryProgress(budget, config.Agent.ProgressIntervalSeconds);
            try
            {
                var result = await budget.RunAsync(ct => app.Agent.RunAsync(PreparePrompt(app.ClipboardTables, prompt), ui, ct));
                ui.EnsureNewLine();
                PrintTurnFooter(ui, app, result, showSession: true);
                return result.Reason == AgentStopReason.Completed && !result.Refused ? 0 : 1;
            }
            catch (OrdinaryRunTimeoutException ex)
            {
                PrintOrdinaryStopped(ui, app, ex.Message, showSession: true);
                return 1;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                PrintOrdinaryStopped(ui, app, "Request stopped. Review saved changes before continuing.", showSession: true);
                return 1;
            }
        }

        static async Task<int> ChatAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var sources = new List<string>();
            var config = CliHost.LoadConfig(options, root, sources);
            var resumeId = CliHost.ResumeId(options, root);
            var ui = new ConsoleUi(config.Agent.ShowReasoning);
            var mcp = await McpCommands.StartAsync(config, root, ui, CancellationToken.None);
            var app = AppHost.Create(root, config, ui, options.Plan ? AgentMode.Plan : (AgentMode?)null, resumeId, mcp);
            try
            {
                ui.WriteLine($"NexaCoder  {config.Llm.Model} @ {config.Llm.BaseUrl}  (context {config.Llm.ContextWindow:N0} tokens)", ConsoleColor.White);
                ui.WriteLine($"Repository: {root}", ConsoleColor.DarkGray);
                if (sources.Count > 0) ui.WriteLine("Config: " + string.Join(", ", sources), ConsoleColor.DarkGray);
                if (app.Wiki is not null) ui.WriteLine("Wiki: " + app.WikiStatus, ConsoleColor.DarkGray);
                if (app.Context.Permissions.Approvals.Count is > 0 and var allowed) ui.WriteLine($"Always allowed here: {allowed} (/permissions shows them)", ConsoleColor.DarkGray);
                foreach (var notice in app.Notices) ui.WriteLine("Warning: " + notice, ConsoleColor.Yellow);
                ui.WriteLine("Type /help for commands. Ctrl+C stops the current task. End a line with \\ to continue it.", ConsoleColor.DarkGray);
                if (!app.Instructions.HasRepositoryFile)
                {
                    ui.WriteLine("This repository has no AGENTS.md: /init has the agent write one, so every session knows how to build and work here.", ConsoleColor.Yellow);
                }

                if (app.Resumed is not null) PrintResumed(ui, app, brief: false);
                AddFolders(app, options, ui);

                CancellationTokenSource? current = null;
                Console.CancelKeyPress += (_, e) =>
                {
                    var running = current;
                    if (running is not null && !running.IsCancellationRequested)
                    {
                        e.Cancel = true;
                        running.Cancel();
                    }
                };

                string? pending = string.IsNullOrWhiteSpace(options.UntrimmedPrompt) ? null : options.UntrimmedPrompt;
                while (true)
                {
                    string? input = pending;
                    pending = null;
                    if (input is null)
                    {
                        ui.Write(app.Agent.Session.Mode == AgentMode.Plan ? "\nplan> " : "\n> ", ConsoleColor.Green);
                        input = ReadInput();
                        if (input is null) break;
                    }

                    if (string.IsNullOrWhiteSpace(input)) continue;

                    using var cts = new CancellationTokenSource();
                    current = cts;
                    try
                    {
                        if (PromptInput.IsSlashCommand(input.Trim()))
                        {
                            var outcome = await HandleCommandAsync(input.Trim(), app, ui, cts.Token);
                            if (outcome.Next is not null)
                            {
                                app.Dispose();
                                app = outcome.Next;
                            }

                            if (outcome.Exit) break;
                            if (outcome.Request is null) continue;
                            input = outcome.Request;
                        }

                        using var budget = new OrdinaryRunBudget(app.Config.Agent.RequestTimeoutSeconds, cts.Token);
                        using var progress = ui.BeginOrdinaryProgress(budget, app.Config.Agent.ProgressIntervalSeconds);
                        try
                        {
                            var done = await budget.RunAsync(ct => app.Subagents.RunAsync(PreparePrompt(app.ClipboardTables, input), ui, ct));
                            ui.EnsureNewLine();
                            if (done.Run is { } run) PrintSubagent(ui, run);
                            else PrintTurnFooter(ui, app, done.Result);
                        }
                        catch (OrdinaryRunTimeoutException ex)
                        {
                            PrintOrdinaryStopped(ui, app, ex.Message, showSession: false);
                        }
                        catch (OperationCanceledException) when (cts.IsCancellationRequested)
                        {
                            PrintOrdinaryStopped(ui, app, "Request stopped. Review saved changes before continuing.", showSession: false);
                        }
                    }
                    finally
                    {
                        current = null;
                    }
                }
            }
            finally
            {
                PrintSavedHint(ui, app);
                app.Dispose();
                mcp?.Dispose();
            }

            return 0;
        }

        static int ListSessions(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var ui = new ConsoleUi(false);
            var store = SessionStore.ForRepository(root, create: false);
            ui.WriteLine($"Sessions in {root}, most recently used first:", ConsoleColor.White);
            if (PrintSessions(ui, store, currentId: null) > 0)
            {
                ui.WriteLine("Continue the newest with 'nexacoder -c', or another with 'nexacoder -s <id>' (a unique part of the id is enough).", ConsoleColor.DarkGray);
            }

            return 0;
        }

        /// <summary>Prints up to 20 saved sessions and returns how many there were.</summary>
        static int PrintSessions(ConsoleUi ui, SessionStore store, string? currentId)
        {
            var sessions = store.List(20);
            if (sessions.Count == 0)
            {
                ui.WriteLine("  No saved sessions yet.", ConsoleColor.DarkGray);
                return 0;
            }

            foreach (var s in sessions)
            {
                bool current = s.Id == currentId;
                var mode = s.Mode == AgentMode.Plan ? " [plan]" : "";
                var summaries = s.Summaries > 0 ? $", {s.Summaries} summar{(s.Summaries == 1 ? "y" : "ies")}" : "";
                ui.WriteLine(
                    $"{(current ? "*" : " ")} {s.Id}  {s.Updated.LocalDateTime:yyyy-MM-dd HH:mm}  {Count(s.Messages, "message"),12}{summaries}{mode}  {s.Title}",
                    current ? ConsoleColor.White : (ConsoleColor?)null);
            }

            return sessions.Count;
        }

        static void PrintResumed(ConsoleUi ui, AppHost app, bool brief)
        {
            var saved = app.Resumed!;
            var session = app.Agent.Session;
            ui.WriteLine(
                $"Continuing session {session.Id} (last used {saved.Updated.LocalDateTime:yyyy-MM-dd HH:mm}, {Count(session.History.Count, "message")}" +
                (session.Summaries > 0 ? $", {session.Summaries} summar{(session.Summaries == 1 ? "y" : "ies")}" : "") +
                $"{(session.Mode == AgentMode.Plan ? ", plan mode" : "")}): {session.Title}",
                ConsoleColor.Cyan);
            if (saved.UncertainToolCalls > 0)
                ui.WriteLine($"  Recovery: {saved.UncertainToolCalls} tool outcome(s) unknown. Inspect the workspace in Plan mode; switch to Build only after review. Do not retry unknown operations blindly.", ConsoleColor.Yellow);
            else if (saved.Repairs > 0) ui.WriteLine($"  Repaired {saved.Repairs} unmatched tool record(s).", ConsoleColor.Yellow);
            if (session.Folders.Added.Count > 0) ui.WriteLine("  Also open: " + string.Join(", ", session.Folders.Added) + " (/add-dir remove closes one)", ConsoleColor.DarkGray);
            if (brief) return;

            var lastRequest = session.History.LastOrDefault(m => m.Role == Roles.User && m.Kind == MessageKind.Normal)?.Content;
            var lastAnswer = session.History.LastOrDefault(m => m.Role == Roles.Assistant && !string.IsNullOrWhiteSpace(m.Content))?.Content;
            if (lastRequest is not null) ui.WriteLine("  Last request: " + OneLine(lastRequest, 160), ConsoleColor.DarkGray);
            if (lastAnswer is not null) ui.WriteLine("  Last answer:  " + OneLine(lastAnswer, 300), ConsoleColor.DarkGray);
        }

        /// <summary>--add-dir: a wrong one stops the start, as the task is about it.</summary>
        static void AddFolders(AppHost app, CliOptions options, ConsoleUi ui)
        {
            foreach (var folder in options.AddDirs)
            {
                var (text, ok) = app.RunAddDir(Path.GetFullPath(folder));
                if (!ok) throw new ArgumentException("--add-dir: " + text);
                ui.WriteLine(text, ConsoleColor.DarkGray);
            }
        }

        /// <summary>"/agent what to find out" starts a subagent; alone it lists them, and with a number it shows one or asks it more.</summary>
        static async Task RunAgentAsync(AppHost app, ConsoleUi ui, string argument, CancellationToken cancellationToken)
        {
            var runs = app.Subagents.Runs;
            var command = AgentCommand.Read(argument, runs, app.Subagents.Own);
            var asked = command.Number is { } number ? runs.Find(number) : null;
            if (command.Action == AgentAction.Show && command.Number is not null)
            {
                if (asked is null) ui.WriteLine($"There is no subagent {command.Number} in this session. /agent lists them.", ConsoleColor.Yellow);
                else
                {
                    ui.WriteLine(asked.Question, ConsoleColor.White); // what the report below answers
                    if (asked.Report.Length > 0) ui.WriteLine(asked.Report, null);
                    PrintSubagent(ui, asked);
                }

                return;
            }

            if (command.LacksTask)
            {
                ui.WriteLine(command.MissingTask(app.Subagents.Own), ConsoleColor.Yellow);
                return;
            }

            if (command.Action == AgentAction.Show)
            {
                foreach (var one in runs.All) PrintSubagent(ui, one, OneLine(one.Task, 80));
                ui.WriteLine(AgentCommand.UsageWith(app.Subagents.Own), ConsoleColor.DarkGray);
                return;
            }

            if (command.Action == AgentAction.AskMore && !asked!.CanAsk)
            {
                ui.WriteLine($"Subagent {asked.Number} cannot be asked anything more.", ConsoleColor.Yellow);
                return;
            }

            try
            {
                if (command.Action == AgentAction.New)
                {
                    ui.WriteLine(OwnAgents.Written(command.Text, app.Subagents.Own.Create(command.Text)), null);
                    return;
                }

                var done = command.Action == AgentAction.AskMore
                    ? await app.Subagents.AskAsync(asked!, command.Text, ui, cancellationToken)
                    : await app.Subagents.StartAsync(command.Kind, command.Text, ui, cancellationToken);
                ui.EnsureNewLine();
                PrintSubagent(ui, done.Run!);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ui.EnsureNewLine();
                ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
            }
            catch (InvalidOperationException ex)
            {
                ui.WriteLine(ex.Message, ConsoleColor.Yellow); // plan mode
            }
        }

        /// <summary>"[subagent 2, explore: done, 6 steps, 72s; /agent 2 <question> asks it more]".</summary>
        static void PrintSubagent(ConsoleUi ui, SubagentRun run, string? task = null)
        {
            var state = run.State switch
            {
                SubagentState.Running => "working",
                SubagentState.Done => "done",
                SubagentState.Unfinished => "not finished",
                SubagentState.Stopped => "stopped",
                _ => "failed",
            };
            ui.WriteLine($"[subagent {run.Number}, {run.Kind.Name}: {state}, {Count(run.Steps, "step")}, {(int)run.Elapsed.TotalSeconds}s{(run.Problem is { } problem ? ", " + problem : "")}" +
                         (task is not null ? "] " + task : run.CanAsk ? $"; /agent {run.Number} <question> asks it more]" : "]"),
                run.State is SubagentState.Done or SubagentState.Running ? ConsoleColor.DarkGray : ConsoleColor.Yellow);
        }

        static void PrintSavedHint(ConsoleUi ui, AppHost app)
        {
            var id = app.Agent.Session.Id;
            if (!File.Exists(app.Store.PathFor(id))) return;
            ui.EnsureNewLine();
            ui.WriteLine($"Session {id} is saved. Continue it with: nexacoder -c   (or: nexacoder -s {id.Substring(id.Length - 4)})", ConsoleColor.DarkGray);
        }

        static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

        static string OneLine(string text, int max)
        {
            var line = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();
            return line.Length <= max ? line : line.Substring(0, max - 3) + "...";
        }

        static string? ReadInput()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var line = ConsoleUi.ReadLine();
                if (line is null) return sb.Length > 0 ? sb.ToString() : null;
                if (line.EndsWith('\\'))
                {
                    sb.Append(line, 0, line.Length - 1).Append('\n');
                    Console.Write("  ");
                    continue;
                }

                sb.Append(line);
                return sb.ToString();
            }
        }

        /// <summary>What a slash command asks the chat loop to do: exit, or continue with another session.</summary>
        sealed class CommandOutcome
        {
            public static readonly CommandOutcome Stay = new();

            public bool Exit { get; init; }

            /// <summary>The session to continue with (/new, /resume); the loop disposes the old one.</summary>
            public AppHost? Next { get; init; }

            /// <summary>A request to send to the agent, as if typed (/init).</summary>
            public string? Request { get; init; }
        }

        static async Task<CommandOutcome> HandleCommandAsync(string input, AppHost app, ConsoleUi ui, CancellationToken cancellationToken)
        {
            var parts = input.Split(' ', 2);
            var command = parts[0].ToLowerInvariant();
            var argument = parts.Length > 1 ? parts[1].Trim() : "";
            var session = app.Agent.Session;
            switch (command)
            {
                case "/exit" or "/quit" or "/q":
                    return new CommandOutcome { Exit = true };
                case "/plan":
                    session.SetModeByUser(AgentMode.Plan);
                    app.Agent.Checkpoint(ui);
                    ui.WriteLine("Plan mode: read-only tools. /build to allow edits again.", ConsoleColor.Yellow);
                    break;
                case "/build":
                    session.SetModeByUser(AgentMode.Build);
                    app.Agent.Checkpoint(ui);
                    ui.WriteLine("Build mode: edits allowed (with approval).", ConsoleColor.Yellow);
                    break;
                case "/undo":
                    RunUndo(app, ui, redo: false);
                    break;
                case "/redo":
                    RunUndo(app, ui, redo: true);
                    break;
                case "/revert":
                    RunRevert(app, ui, argument);
                    break;
                case "/changes":
                    PrintChanges(app, ui);
                    break;
                case "/diff":
                    PrintChangeDiffs(app, ui, argument);
                    break;
                case "/compact":
                    try
                    {
                        if (await app.Agent.CompactAsync(ui, cancellationToken) > 0)
                        {
                            var summary = session.History[0].Content ?? "";
                            ui.WriteLine(summary.Substring(Math.Min(summary.Length, Compactor.SummaryHeader.Length)).Trim(), ConsoleColor.DarkGray);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
                    }

                    break;
                case "/new" or "/clear":
                    var fresh = AppHost.Create(app.Root, app.Config, ui, session.Mode, mcp: app.Mcp, folders: session.Folders.Added);
                    ui.WriteLine(
                        session.History.Count > 0 ? $"New session {fresh.Agent.Session.Id}. The previous one stays saved as {session.Id}." : "New session.",
                        ConsoleColor.Yellow);
                    return new CommandOutcome { Next = fresh };
                case "/sessions":
                    if (PrintSessions(ui, app.Store, session.Id) > 0) ui.WriteLine("Continue one with /resume <id> (a unique part of the id is enough).", ConsoleColor.DarkGray);
                    break;
                case "/resume":
                    if (argument.Length == 0)
                    {
                        PrintSessions(ui, app.Store, session.Id);
                        ui.WriteLine("Usage: /resume <id>", ConsoleColor.Yellow);
                        break;
                    }

                    var id = app.Store.Resolve(argument, out var problem);
                    if (id is null)
                    {
                        ui.WriteLine(problem!, ConsoleColor.Yellow);
                        break;
                    }

                    if (id == session.Id)
                    {
                        ui.WriteLine("That is the current session.", ConsoleColor.Yellow);
                        break;
                    }

                    AppHost next;
                    try
                    {
                        next = AppHost.Create(app.Root, app.Config, ui, mode: null, resumeId: id, mcp: app.Mcp);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
                    {
                        ui.WriteLine(ex.Message, ConsoleColor.Yellow);
                        break;
                    }

                    PrintResumed(ui, next, brief: false);
                    return new CommandOutcome { Next = next };
                case "/init":
                    if (session.Mode == AgentMode.Plan)
                    {
                        ui.WriteLine("Plan mode cannot write files: /build first, then /init.", ConsoleColor.Yellow);
                        break;
                    }

                    ui.WriteLine($"Writing {ProjectInstructions.FileName}: the agent looks at the repository first.", ConsoleColor.Yellow);
                    return new CommandOutcome { Request = ProjectInstructions.InitRequest };
                case "/add-dir":
                    var (added, ok) = app.RunAddDir(argument);
                    ui.WriteLine(added, ok ? ConsoleColor.DarkGray : ConsoleColor.Yellow);
                    break;
                case "/remember":
                    RunRemember(app, ui, argument);
                    break;
                case "/memory":
                    RunMemory(app, ui, argument);
                    break;
                case "/mcp":
                    await McpCommands.RunCommandAsync(app.Mcp, ui, argument, cancellationToken);
                    break;
                case "/skills":
                    ui.WriteLine(app.Agent.Skills?.Describe(app.Config) ?? "No skills.", ConsoleColor.DarkGray);
                    break;
                case "/tools":
                    ui.WriteLine(app.Agent.RunToolsCommand(argument), ConsoleColor.DarkGray);
                    break;
                case "/goal":
                    await RunGoalAsync(app, ui, argument, cancellationToken);
                    break;
                case "/agent" or "/agents":
                    await RunAgentAsync(app, ui, argument, cancellationToken);
                    break;
                case "/web":
                    app.Config.Web.Enabled = argument.Trim().ToLowerInvariant() switch
                    {
                        "on" => true,
                        "off" => false,
                        _ => !app.Config.Web.Enabled,
                    };
                    ui.WriteLine(app.Config.Web.Enabled
                        ? "Web on: web_fetch" + (WebTools.SearchAvailable(app.Config.Web.Search) ? " and web_search"
                            : app.Config.Web.Search.IsConfigured ? " (Google search runs only in the desktop app)" : " (web_search needs web.search in the settings)") +
                          ". Each page asks first; after web content is read, commands ask again."
                        : "Web off: the agent has no web tools.", ConsoleColor.DarkGray);
                    break;
                case "/computer":
                    app.Config.Computer.Enabled = argument.Trim().ToLowerInvariant() switch
                    {
                        "on" => true,
                        "off" => false,
                        _ => !app.Config.Computer.Enabled,
                    };
                    ui.WriteLine(ScreenTools.StateText(app.Config), ConsoleColor.DarkGray);
                    break;
                case "/output":
                    var llm = app.Config.Llm;
                    if (argument.Trim().Length > 0)
                    {
                        if (!OutputLimit.TryRead(argument, llm.ContextWindow, out var outputTokens, out var outputError))
                        {
                            ui.WriteLine(outputError, ConsoleColor.Yellow);
                            break;
                        }

                        llm.GivenMaxOutputTokens = outputTokens;
                    }

                    ui.WriteLine($"Replies up to {OutputLimit.Format(llm.MaxOutputTokens)} tokens{(llm.GivenMaxOutputTokens is null ? " (the default)" : "")}. " +
                        $"/output 8192 changes it for this run, /output default goes back to {OutputLimit.Format(LlmOptions.DefaultMaxOutputTokens)}; llm.maxOutputTokens in the settings keeps it.", ConsoleColor.DarkGray);
                    break;
                case "/permissions":
                    RunPermissions(app, ui, argument);
                    break;
                case "/status":
                    var estimated = TokenEstimator.Estimate(session.History);
                    ui.WriteLine(
                        $"session {session.Id}, mode {session.Mode}, {session.History.Count} messages, ~{estimated:N0} tokens of history " +
                        $"(context {app.Config.Llm.ContextWindow:N0}), last prompt {session.LastUsage?.PromptTokens.ToString("N0") ?? "?"} tokens, " +
                        $"{session.Summaries} summar{(session.Summaries == 1 ? "y" : "ies")}, {Count(app.Agent.Undo.ChangedFiles().Count, "changed file")}, " +
                        $"automatic check: {app.Config.Build.Verify}, compaction: {app.Config.Agent.Compaction}.\n" +
                        app.Agent.DescribePromptCost() + "\n" +
                        $"Instructions: {(app.Instructions.ExistingFiles.Count == 0 ? "none (/init writes AGENTS.md)" : string.Join(", ", app.Instructions.ExistingFiles))}\n" +
                        $"Memory: {app.Memory.Describe(app.Config.Agent.Memory)}\n" +
                        $"Wiki: {app.WikiStatus}\n" +
                        (CompanyPolicy.Current.Exists ? $"Company policy: {CompanyPolicy.Current.Summary}\n" : "") +
                        (session.Folders.Added.Count == 0 ? "" : $"Also open: {string.Join(", ", session.Folders.Added)}\n") +
                        $"Saved: {app.Store.PathFor(session.Id)}\nLog:   {app.Log.FilePath}",
                        ConsoleColor.DarkGray);
                    break;
                case "/help":
                    ui.WriteLine(
                        "/plan          read-only mode: investigate and propose a plan\n" +
                        "/build         allow edits again\n" +
                        "/undo          take back the last request: its file changes and its messages (repeatable)\n" +
                        "/redo          put back what /undo or /revert took back\n" +
                        "/revert <file> take back the changes to one file, whichever request made them; all: to every file\n" +
                        "/changes       files changed in this session\n" +
                        "/diff [file]   show those changes\n" +
                        "/compact       summarize the conversation so far, to free context\n" +
                        "/new           start a new session (the current one stays saved; /clear does the same)\n" +
                        "/sessions      list the saved sessions of this repository\n" +
                        "/resume <id>   continue a saved session\n" +
                        "/add-dir <dir> open another folder too, such as a second project to compare with; alone: which are open; remove <dir> closes one\n" +
                        "/init          have the agent write AGENTS.md: how to build, test and work in this repository\n" +
                        "/remember <n>  add a note to AGENTS.md, which every request reads (--user <n>: ~/.nexacoder/AGENTS.md, every repository)\n" +
                        "/memory        what the model saved for later sessions (.nexacoder/memory.md); /memory clear deletes it\n" +
                        "/skills        guides for kinds of code (C#, WPF, Windows Forms, your own) that go with a request\n" +
                        "/status        session, mode, context use, files\n" +
                        "/mcp           MCP servers and their tools; start, stop or restart <name>\n" +
                        "/tools         which tools the last request got; /tools all (or ask, change, run, research) chooses for the next one\n" +
                        "/goal <what> --check <check> ...  go on until every check passes (build; test [filter]; run <command>; file <path> has <regex>)\n" +
                        "/goal          how far it came; /goal resume goes on, /goal undo takes back all its rounds, /goal clear forgets it\n" +
                        "/permissions   what runs without asking; /permissions <action> <allow|ask|deny> changes it\n" +
                        "/agent <task>  a subagent looks something up, and only its report comes into this conversation; review: it checks the changes\n" +
                        "/agent [n] ... the subagents of this session; with a number: show one, or ask it more\n" +
                        "/web [on|off]  let the agent fetch web pages and search (web.search); off by default\n" +
                        "/computer [on|off]  let the agent read the windows of other programs as text; off by default\n" +
                        "/output [n]    the longest reply in tokens, for this run: 8192, 8k, or default (25,000)\n" +
                        "/exit          quit (the session stays saved: nexacoder -c continues it)",
                        ConsoleColor.DarkGray);
                    break;
                default:
                    ui.WriteLine($"Unknown command {command}. Try /help.", ConsoleColor.Yellow);
                    break;
            }

            return CommandOutcome.Stay;
        }

        /// <summary>/remember [--user] &lt;note&gt;: adds a line to AGENTS.md, which every later request reads. Alone: which files it reads.</summary>
        static void RunRemember(AppHost app, ConsoleUi ui, string argument)
        {
            var (note, user) = ProjectInstructions.ParseRemember(argument);
            if (note.Length == 0)
            {
                var files = app.Instructions.ExistingFiles;
                ui.WriteLine(files.Count == 0 ? "No AGENTS.md yet: /init writes one." : "The agent reads: " + string.Join(", ", files), ConsoleColor.DarkGray);
                ui.WriteLine(
                    $"Usage: /remember <note> adds it to {app.Instructions.RepositoryFile}; /remember --user <note> to {ProjectInstructions.UserFilePath}, for every repository.",
                    ConsoleColor.Yellow);
                return;
            }

            try
            {
                var path = app.Instructions.Remember(note, user);
                ui.WriteLine($"Saved to {path}. Every request reads it from now on.", ConsoleColor.Yellow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ui.WriteLine("Could not save the note: " + ex.Message, ConsoleColor.Yellow);
            }
        }

        /// <summary>/memory shows .nexacoder/memory.md, what the model saved with its remember tool; /memory clear deletes it.</summary>
        static void RunMemory(AppHost app, ConsoleUi ui, string argument)
        {
            var memory = app.Memory;
            if (argument.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    ui.WriteLine(memory.Clear() ? $"Deleted {memory.FilePath}. Sessions started from now on begin without it." : "Nothing is saved.", ConsoleColor.Yellow);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ui.WriteLine("Could not delete it: " + ex.Message, ConsoleColor.Yellow);
                }

                return;
            }

            if (argument.Length > 0)
            {
                ui.WriteLine("Usage: /memory shows what the model saved for later sessions; /memory clear deletes it.", ConsoleColor.Yellow);
                return;
            }

            if (!app.Config.Agent.Memory) ui.WriteLine("agent.memory is off: the model has no remember tool and does not read this file.", ConsoleColor.Yellow);
            var text = memory.Read();
            if (text.Length == 0)
            {
                ui.WriteLine($"Nothing saved yet. The model saves facts about this repository with its remember tool, in {memory.FilePath}.", ConsoleColor.DarkGray);
                return;
            }

            ui.WriteLine(memory.FilePath + ":\n" + text, ConsoleColor.DarkGray);
            ui.WriteLine("Edit the file to change it, or /memory clear to delete it. A new session reads it.", ConsoleColor.DarkGray);
        }

        /// <summary>/permissions shows the defaults and what "always" allowed; "/permissions edit allow", "auto on" and "forget 1" change them.</summary>
        static void RunPermissions(AppHost app, ConsoleUi ui, string argument)
        {
            var engine = app.Context.Permissions;
            var words = argument.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 2 && words[0].Equals("auto", StringComparison.OrdinalIgnoreCase) && words[1].ToLowerInvariant() is "on" or "off")
            {
                // The config is shared with sessions that /new and /resume start, so they keep the change.
                engine.AutoApprove = app.Config.AutoApprove = words[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                ui.WriteLine(engine.AutoApprove ? "Auto-approve on: ordinary edits/builds/tests can proceed; sensitive resources and commands still require approval or an explicit owner rule."
                    : CompanyPolicy.Current.AllowsAutoApprove ? "Auto-approve off." : "Auto-approve stays off. " + CompanyPolicy.Current.AutoApproveRefused, ConsoleColor.Yellow);
                return;
            }

            if (words.Length > 0)
            {
                ui.WriteLine(app.ChangePermissions(argument).Text, ConsoleColor.Yellow);
                return;
            }

            var sb = new StringBuilder("Defaults (allow: no question, ask: approve each time, deny: blocked):\n");
            foreach (var action in PermissionEngine.ConfigurableActions)
            {
                var value = engine.DefaultEffects[action];
                var changed = value != PermissionEngine.BuiltInDefaults[action] ? $"   (built-in: {Name(PermissionEngine.BuiltInDefaults[action])})" : "";
                sb.Append("  ").Append(action.PadRight(20)).Append(Name(value)).Append(changed).Append('\n');
            }

            sb.Append("Always: reading .env and key files asks, and so do the folders outside this one where programs keep sign-ins (.ssh, AppData, ...); editing .git is denied, and a command that chains or redirects (&&, |, >) is asked about even when commands are allowed.\n");
            if (engine.CustomRules.Count > 0)
            {
                sb.Append(CompanyPolicy.Current.Rules.Count > 0 ? "Rules from nexacoder.json and the company policy:\n" : "Rules from nexacoder.json (applied after the defaults; the last match wins):\n");
                foreach (var rule in engine.CustomRules) sb.Append("  ").Append(rule.Action).Append(' ').Append(rule.Path).Append(' ').Append(Name(rule.Effect)).Append('\n');
            }

            var approvals = engine.Approvals;
            if (approvals.Count > 0)
            {
                sb.Append("Always allowed in this project, by your answers:\n");
                for (int i = 0; i < approvals.Count; i++) sb.Append($"  {i + 1}. {approvals[i].Text}   ({approvals[i].Detail})\n");
                sb.Append("  Ask again: /permissions forget <number>, /permissions forget all.\n");
            }

            if (engine.Saved?.Problem is { } problem) sb.Append(problem).Append('\n');
            sb.Append("Auto-approve: ").Append(engine.AutoApprove ? "on: ordinary edits/builds/tests" : "off").Append('\n');
            sb.Append("Change for this run: /permissions <action> <allow|ask|deny>, /permissions auto <on|off>.\n");
            sb.Append("Keep a change: \"defaultPermissions\" in nexacoder.json next to nexacoder.exe or in ~/.nexacoder/config.json.");
            ui.WriteLine(sb.ToString(), ConsoleColor.DarkGray);

            static string Name(PermissionEffect effect) => effect.ToString().ToLowerInvariant();
        }

        static void RunUndo(AppHost app, ConsoleUi ui, bool redo)
        {
            var undo = app.Agent.Undo;
            var plan = redo ? undo.PlanRedo() : undo.PlanUndo();
            if (plan is null)
            {
                ui.WriteLine(redo ? "Nothing to redo." : "Nothing to undo.", ConsoleColor.Yellow);
                return;
            }

            TakeBack(app, ui, plan);
        }

        /// <summary>/revert: the changes to one file, or to every file, back to before NexaCoder first changed them.</summary>
        static void RunRevert(AppHost app, ConsoleUi ui, string argument)
        {
            var undo = app.Agent.Undo;
            bool all = argument.Equals("all", StringComparison.OrdinalIgnoreCase);
            var files = all ? undo.ChangedFiles() : argument.Length == 0 ? Array.Empty<ChangedFile>() : undo.Matching(argument);
            if (undo.ChangedFiles().Count == 0) ui.WriteLine("No changed files in this session.", ConsoleColor.Yellow);
            else if (argument.Length == 0) ui.WriteLine("Usage: /revert <file> (a part of the path is enough), or /revert all. /changes lists the changed files.", ConsoleColor.Yellow);
            else if (files.Count == 0) ui.WriteLine($"No changed file matches '{argument}'. /changes lists them.", ConsoleColor.Yellow);
            else if (files.Count > 1 && !all) ui.WriteLine($"'{argument}' matches {files.Count} files. Which one? " + string.Join(", ", files.Select(f => app.Context.Display(f.Target))), ConsoleColor.Yellow);
            else if (undo.PlanRevert(files.Select(f => f.Target)) is { } plan) TakeBack(app, ui, plan);
        }

        static void TakeBack(AppHost app, ConsoleUi ui, UndoPlan plan)
        {
            var undo = app.Agent.Undo;
            bool redo = plan.IsRedo;
            var what = plan.IsRevert ? $"the changes to {(plan.Files.Count == 1 ? app.Context.Display(plan.Files[0].Target) : Count(plan.Files.Count, "file"))}"
                : plan.Turn > 0 ? $"request #{plan.Turn}" : "the changes of an earlier version of this session";
            var request = plan.Request is null ? "" : ": " + OneLine(plan.Request, 70);
            ui.WriteLine($"{(redo ? "Redo" : "Undo")} {what}{request}", ConsoleColor.Yellow);
            foreach (var file in plan.Files)
            {
                var display = app.Context.Display(file.Target);
                var action = file.Source is null ? "delete " : redo ? "re-apply" : "restore";
                var note = file.Source is null && !redo ? "  (NexaCoder created it)" : "";
                ui.WriteLine($"  {action} {display}{note}", null);
                if (file.ChangedSince)
                {
                    ui.WriteLine(
                        redo ? "           changed after the undo: those changes will be lost"
                             : "           changed after NexaCoder wrote it: those changes will be lost",
                        ConsoleColor.Red);
                }
            }

            if (plan.Files.Count == 0) ui.WriteLine("  (no file changes)", ConsoleColor.DarkGray);
            if (plan.Commands.Count > 0)
            {
                ui.WriteLine("  Not undone: what these commands did: " + string.Join("; ", plan.Commands.Select(c => OneLine(c, 60))), ConsoleColor.DarkGray);
            }

            if (plan.RewindsConversation)
            {
                ui.WriteLine(redo ? "  The request and its answer return to the conversation." : "  The request and its answer leave the conversation.", ConsoleColor.DarkGray);
            }
            else if (!redo && plan.Turn > 0)
            {
                ui.WriteLine("  The conversation keeps it (it was summarized); the model is told the files were restored.", ConsoleColor.DarkGray);
            }

            if ((plan.HasConflicts || (plan.IsRevert && !redo && plan.Files.Count > 1)) && !ui.Confirm(redo ? "Redo anyway?" : plan.HasConflicts ? "Undo anyway?" : "Undo all of these?"))
            {
                ui.WriteLine("Nothing changed.", ConsoleColor.Yellow);
                return;
            }

            var outcome = redo ? undo.Redo(plan) : undo.Undo(plan);
            foreach (var failure in outcome.Failed) ui.WriteLine("  could not put back " + failure, ConsoleColor.Red);
            var done = outcome.Changed.Count == 0 ? "Done" : $"{(redo ? "Re-applied" : "Restored")} {Count(outcome.Changed.Count, "file")}";
            ui.WriteLine(done + (redo ? "." : ". /redo puts it back."), ConsoleColor.Yellow);
            app.Agent.Checkpoint(ui);
        }

        static async Task RunGoalAsync(AppHost app, ConsoleUi ui, string argument, CancellationToken cancellationToken)
        {
            var session = app.Agent.Session;
            var runner = new GoalRunner(app.Agent, app.Config.Agent.Goal);
            try
            {
                switch (argument.ToLowerInvariant())
                {
                    case "":
                        ui.WriteLine(session.Goal?.Describe() ?? "No goal. Start one: /goal Add cancel to OrderService --check build --check \"test OrderTests\"\n" + GoalChecks.Help, ConsoleColor.DarkGray);
                        return;
                    case "clear":
                        session.Goal = null;
                        app.Agent.Checkpoint(ui);
                        ui.WriteLine("The goal is forgotten; its changes stay.", ConsoleColor.Yellow);
                        return;
                    case "undo":
                        UndoGoal(app, ui);
                        return;
                    case "resume":
                        PrintGoal(ui, await runner.ResumeAsync(ui, cancellationToken));
                        return;
                    default:
                        GoalSpec spec;
                        if (argument.Contains("--check")) spec = GoalSpec.Parse(argument);
                        else if (GoalSpec.HasPersistentFlag(argument) || app.Config.Agent.Goal.CumulativeLimits)
                            throw new ArgumentException("Persistent goals require explicit --check conditions.");
                        else
                        {
                            var proposed = await runner.ProposeChecksAsync(argument, cancellationToken);
                            spec = GoalSpec.Create(argument, proposed);
                            ui.WriteLine("The goal is reached when these pass:\n" + spec.ListChecks(), ConsoleColor.Yellow);
                            if (!ui.Confirm("Start?"))
                            {
                                ui.WriteLine("Not started. Give your own with --check. " + GoalChecks.Help, ConsoleColor.Yellow);
                                return;
                            }
                        }

                        PrintGoal(ui, await runner.StartAsync(spec, ui, cancellationToken));
                        return;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                ui.WriteLine(ex.Message, ConsoleColor.Yellow);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ui.WriteLine("Cancelled.", ConsoleColor.Yellow);
            }
        }

        static void PrintGoal(ConsoleUi ui, GoalState state)
        {
            ui.EnsureNewLine();
            ui.WriteLine(state.Describe(), state.Status == GoalStatus.Done ? ConsoleColor.Green : ConsoleColor.Yellow);
        }

        static void UndoGoal(AppHost app, ConsoleUi ui)
        {
            var undo = app.Agent.Undo;
            if (app.Agent.Session.Goal is not { } goal || undo.PlanUndo() is not { } newest || newest.Turn < goal.StartTurn)
            {
                ui.WriteLine("No goal to undo.", ConsoleColor.Yellow);
                return;
            }

            int lastRound = goal.Rounds.Count == 0 ? goal.StartTurn : goal.Rounds[goal.Rounds.Count - 1].Turn;
            var conflicts = undo.ConflictsSince(goal.StartTurn);
            if (newest.Turn > lastRound) ui.WriteLine("  Requests after the goal are taken back too.", ConsoleColor.Yellow);
            foreach (var file in conflicts) ui.WriteLine($"  {app.Context.Display(file)} changed after NexaCoder wrote it: those changes will be lost", ConsoleColor.Red);
            if ((conflicts.Count > 0 || newest.Turn > lastRound) && !ui.Confirm("Undo anyway?"))
            {
                ui.WriteLine("Nothing changed.", ConsoleColor.Yellow);
                return;
            }

            var outcome = undo.UndoSince(goal.StartTurn);
            foreach (var failure in outcome.Failed) ui.WriteLine("  could not put back " + failure, ConsoleColor.Red);
            if (outcome.Failed.Count == 0) app.Agent.Session.Goal = null;
            ui.WriteLine($"Restored {Count(outcome.Changed.Count, "file")}. /redo puts back one round at a time. What commands did is not undone.", ConsoleColor.Yellow);
            app.Agent.Checkpoint(ui);
        }

        static void PrintChanges(AppHost app, ConsoleUi ui)
        {
            var files = app.Agent.Undo.ChangedFiles();
            if (files.Count == 0)
            {
                ui.WriteLine("No changed files that /undo can take back in this session.", ConsoleColor.Yellow);
                return;
            }

            ui.WriteLine("Files changed in this session, compared with before NexaCoder changed them:", ConsoleColor.DarkGray);
            var turns = new SortedSet<int>();
            foreach (var file in files)
            {
                var display = app.Context.Display(file.Target);
                string stat;
                try
                {
                    var diff = file.Diff(display, maxLines: 0);
                    stat = !file.Exists ? "D  deleted"
                        : file.Original is null ? $"A  +{diff.Added}"
                        : diff.Added + diff.Removed == 0 ? "   unchanged again"
                        : $"M  +{diff.Added} -{diff.Removed}";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    stat = "?  " + ex.Message;
                }

                ui.WriteLine($"  {stat,-18} {display}  ({string.Join(", ", file.Turns.Select(t => t > 0 ? "#" + t : "earlier"))})", null);
                foreach (var t in file.Turns) turns.Add(t);
            }

            foreach (var t in turns)
            {
                if (app.Agent.Undo.RequestOf(t) is { } text) ui.WriteLine($"  #{t}: {OneLine(text, 90)}", ConsoleColor.DarkGray);
            }

            ui.WriteLine("/diff [file] shows the changes. /undo takes back the newest request, /revert <file> the changes to one file.", ConsoleColor.DarkGray);
        }

        static void PrintChangeDiffs(AppHost app, ConsoleUi ui, string filter)
        {
            var files = app.Agent.Undo.ChangedFiles();
            if (filter.Length > 0)
            {
                var wanted = filter.Replace('\\', '/');
                files = files.Where(f => app.Context.Display(f.Target).Replace('\\', '/').IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            }

            if (files.Count == 0)
            {
                ui.WriteLine(filter.Length > 0 ? $"No changed file matches '{filter}'. /changes lists them." : "No changed files in this session.", ConsoleColor.Yellow);
                return;
            }

            foreach (var file in files)
            {
                var display = app.Context.Display(file.Target);
                try
                {
                    var diff = file.Diff(display);
                    if (diff.Added + diff.Removed == 0) ui.WriteLine($"{display}: unchanged again", ConsoleColor.DarkGray);
                    else ui.PrintDiff(diff.Text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ui.WriteLine($"{display}: {ex.Message}", ConsoleColor.Red);
                }
            }
        }

        static void PrintOrdinaryStopped(ConsoleUi ui, AppHost app, string message, bool showSession)
        {
            ui.EnsureNewLine();
            ui.OnNotice(message);
            ui.WriteLine(showSession ? $"[incomplete | session {app.Agent.Session.Id} (continue with -c)]" : "[incomplete]", ConsoleColor.DarkGray);
        }

        static void PrintTurnFooter(ConsoleUi ui, AppHost app, AgentRunResult result, bool showSession = false)
        {
            var usage = app.Agent.Session.LastUsage;
            var parts = new List<string> { $"{result.Steps} step{(result.Steps == 1 ? "" : "s")}" };
            if (usage is not null) parts.Add($"prompt {usage.PromptTokens:N0} / {app.Config.Llm.ContextWindow:N0} tokens");
            if (result.Reason == AgentStopReason.CheckFailed) parts.Add("automatic check failed");
            else if (result.Reason != AgentStopReason.Completed) parts.Add(result.Reason.ToString().ToLowerInvariant());
            if (showSession) parts.Add($"session {app.Agent.Session.Id} (continue with -c)");
            ui.WriteLine("[" + string.Join(" | ", parts) + "]", ConsoleColor.DarkGray);
        }

        const string ConfigTemplate = @"{
  // NexaCoder configuration for this repository. It overrides nexacoder.json next to nexacoder.exe and ~/.nexacoder/config.json.
  ""llm"": {
    // llama.cpp: http://127.0.0.1:8080/v1   Ollama: http://127.0.0.1:11434/v1   LM Studio: http://127.0.0.1:1234/v1
    // vLLM: http://127.0.0.1:8000/v1   SGLang: http://127.0.0.1:30000/v1
    ""baseUrl"": ""http://127.0.0.1:8080/v1"",
    // The API key does not go here: everyone who gets the repository could read it. Put llm.apiKey in nexacoder.json next to
    // nexacoder.exe or in ~/.nexacoder/config.json, with llm.baseUrl there naming the same server.
    ""model"": ""qwen3-coder"",
    // Must match the server's real context size (llama-server -c, OLLAMA_CONTEXT_LENGTH, vLLM --max-model-len, SGLang --context-length).
    ""contextWindow"": 32768,
    // maxOutputTokens: the longest reply, thinking included; left out, 25000, as far as the context window has room beside the prompt.
    // temperature, topP, topK, repetitionPenalty: left out, the values recommended for the model (Qwen3, gpt-oss, ...) are sent.
    // ""native"" uses the tool_calls API; ""text"" asks the model for <tool_call> blocks (see: nexacoder toolcheck).
    ""toolMode"": ""native"",
    ""proxy"": ""none""
  },
  ""agent"": {
    ""maxSteps"": 40,
    // warn | reject | off: what to do when an edit introduces C# syntax errors
    ""syntaxCheck"": ""warn""
  },
  ""build"": {
    // Solution or project for the build/test tools (default: the only .sln). Try it with: nexacoder check
    ""target"": null,
    // auto | dotnet | msbuild (MSBuild.exe and vstest.console.exe from Visual Studio, found with vswhere)
    ""tool"": ""auto"",
    // build | test | off: checked automatically when the agent finishes after changing code
    ""verify"": ""build"",
    ""maxFixAttempts"": 3
  },
  // Rules are added after the defaults; the last match wins. Effects: allow | ask | deny.
  ""permissions"": [
    // { ""action"": ""edit"", ""path"": ""src/**"", ""effect"": ""allow"" },
    // { ""action"": ""edit"", ""path"": ""**/*.Designer.cs"", ""effect"": ""deny"" },
    // { ""action"": ""command"", ""path"": ""git status*"", ""effect"": ""allow"" }
  ]
}
";
    }
}
