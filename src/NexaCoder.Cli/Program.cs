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
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;

namespace NexaCoder.Cli
{
    internal static class Program
    {
        static async Task<int> Main(string[] args)
        {
            SetUpConsole();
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
                    "eval" => await EvalRunner.RunAsync(options),
                    "check" => await CheckCommand.RunAsync(options),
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

        static int Init(CliOptions options)
        {
            var root = AppHost.ResolveRoot(options);
            var path = Path.Combine(root, NexaConfig.ProjectFileName);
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
            return NexaCoder.Core.Files.TextFile.Decode(buffer.ToArray()).Text;
        }

        static async Task<int> RunOnceAsync(CliOptions options)
        {
            var prompt = options.Prompt;
            if (prompt.Length == 0 && Console.IsInputRedirected) prompt = (await ReadPipedInputAsync()).Trim();
            if (prompt.Length == 0) throw new ArgumentException("run needs a task, e.g. nexacoder run \"add null checks to OrderService\"");

            var root = AppHost.ResolveRoot(options);
            var config = AppHost.LoadConfig(options, root);
            var ui = new ConsoleUi(config.Agent.ShowReasoning);
            using var app = AppHost.Create(root, config, ui, options.Plan ? AgentMode.Plan : AgentMode.Build);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            var result = await app.Agent.RunAsync(prompt, ui, cts.Token);
            ui.EnsureNewLine();
            PrintTurnFooter(ui, app, result);
            return result.Reason == AgentStopReason.Completed ? 0 : 1;
        }

        static async Task<int> ChatAsync(CliOptions options)
        {
            var root = AppHost.ResolveRoot(options);
            var sources = new List<string>();
            var config = AppHost.LoadConfig(options, root, sources);
            var ui = new ConsoleUi(config.Agent.ShowReasoning);
            using var app = AppHost.Create(root, config, ui, options.Plan ? AgentMode.Plan : AgentMode.Build);

            ui.WriteLine($"NexaCoder  {config.Llm.Model} @ {config.Llm.BaseUrl}  (context {config.Llm.ContextWindow:N0} tokens)", ConsoleColor.White);
            ui.WriteLine($"Repository: {root}", ConsoleColor.DarkGray);
            if (sources.Count > 0) ui.WriteLine("Config: " + string.Join(", ", sources), ConsoleColor.DarkGray);
            ui.WriteLine("Type /help for commands. Ctrl+C stops the current task. End a line with \\ to continue it.", ConsoleColor.DarkGray);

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

            string? pending = options.Prompt.Length > 0 ? options.Prompt : null;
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

                input = input.Trim();
                if (input.Length == 0) continue;
                if (input.StartsWith('/'))
                {
                    if (!HandleCommand(input, app, ui)) break;
                    continue;
                }

                using var cts = new CancellationTokenSource();
                current = cts;
                try
                {
                    var result = await app.Agent.RunAsync(input, ui, cts.Token);
                    ui.EnsureNewLine();
                    PrintTurnFooter(ui, app, result);
                }
                finally
                {
                    current = null;
                }
            }

            return 0;
        }

        static string? ReadInput()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var line = Console.ReadLine();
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

        /// <summary>Returns false to exit.</summary>
        static bool HandleCommand(string input, AppHost app, ConsoleUi ui)
        {
            var command = input.Split(' ', 2)[0].ToLowerInvariant();
            var session = app.Agent.Session;
            switch (command)
            {
                case "/exit" or "/quit" or "/q":
                    return false;
                case "/plan":
                    session.Mode = AgentMode.Plan;
                    ui.WriteLine("Plan mode: read-only tools. /build to allow edits again.", ConsoleColor.Yellow);
                    break;
                case "/build":
                    session.Mode = AgentMode.Build;
                    ui.WriteLine("Build mode: edits allowed (with approval).", ConsoleColor.Yellow);
                    break;
                case "/undo":
                    var restored = app.Context.Backups.Undo();
                    if (restored is null)
                    {
                        ui.WriteLine("Nothing to undo.", ConsoleColor.Yellow);
                    }
                    else
                    {
                        var display = app.Context.Display(restored);
                        ui.WriteLine($"Restored {display}.", ConsoleColor.Yellow);
                        app.Agent.AddNote($"The user undid your last change to {display}. Read it again before editing it.");
                    }

                    break;
                case "/clear":
                    session.History.Clear();
                    ui.WriteLine("Conversation cleared.", ConsoleColor.Yellow);
                    break;
                case "/status":
                    var estimated = TokenEstimator.Estimate(session.History);
                    ui.WriteLine(
                        $"mode {session.Mode}, {session.History.Count} messages, ~{estimated:N0} tokens of history " +
                        $"(context {app.Config.Llm.ContextWindow:N0}), last prompt {session.LastUsage?.PromptTokens.ToString("N0") ?? "?"} tokens, " +
                        $"{app.Context.Backups.Count} undoable changes, automatic check: {app.Config.Build.Verify}. Log: {app.Log.FilePath}",
                        ConsoleColor.DarkGray);
                    break;
                case "/help":
                    ui.WriteLine(
                        "/plan   read-only mode: investigate and propose a plan\n" +
                        "/build  allow edits again\n" +
                        "/undo   restore the file changed most recently (repeatable)\n" +
                        "/clear  forget the conversation\n" +
                        "/status mode, context use, log file\n" +
                        "/exit   quit",
                        ConsoleColor.DarkGray);
                    break;
                default:
                    ui.WriteLine($"Unknown command {command}. Try /help.", ConsoleColor.Yellow);
                    break;
            }

            return true;
        }

        static void PrintTurnFooter(ConsoleUi ui, AppHost app, AgentRunResult result)
        {
            var usage = app.Agent.Session.LastUsage;
            var parts = new List<string> { $"{result.Steps} step{(result.Steps == 1 ? "" : "s")}" };
            if (usage is not null) parts.Add($"prompt {usage.PromptTokens:N0} / {app.Config.Llm.ContextWindow:N0} tokens");
            if (result.Reason == AgentStopReason.CheckFailed) parts.Add("automatic check failed");
            else if (result.Reason != AgentStopReason.Completed) parts.Add(result.Reason.ToString().ToLowerInvariant());
            ui.WriteLine("[" + string.Join(" | ", parts) + "]", ConsoleColor.DarkGray);
        }

        const string ConfigTemplate = @"{
  // NexaCoder configuration for this repository. ~/.nexacoder/config.json is loaded first.
  ""llm"": {
    // llama.cpp: http://127.0.0.1:8080/v1   Ollama: http://127.0.0.1:11434/v1   LM Studio: http://127.0.0.1:1234/v1
    ""baseUrl"": ""http://127.0.0.1:8080/v1"",
    ""model"": ""qwen3-coder"",
    // Must match the server's real context size (llama-server -c, OLLAMA_CONTEXT_LENGTH).
    ""contextWindow"": 32768,
    ""maxOutputTokens"": 4096,
    ""temperature"": 0.2,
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
