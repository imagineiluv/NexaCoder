using System;
using System.Collections.Generic;
using System.Linq;

namespace NexaCoder.Cli
{
    internal sealed class CliOptions
    {
        static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
        {
            "chat", "run", "ping", "toolcheck", "imagecheck", "eval", "check", "recipe", "sdk-stdio", "worktree", "sessions", "projects", "refs", "flow", "mcp", "policy", "export-trajectories", "init", "help", "version",
        };

        public string Command { get; private set; } = "chat";
        public List<string> Arguments { get; } = new();
        public string? Root { get; private set; }
        public string? ConfigPath { get; private set; }
        public string? Model { get; private set; }
        public string? BaseUrl { get; private set; }
        public bool Plan { get; private set; }
        public bool Test { get; private set; }
        public bool Yes { get; private set; }
        public int? MaxSteps { get; private set; }
        public string? Filter { get; private set; }

        /// <summary>eval: how many times each task runs (the score uses the pass rate).</summary>
        public int Repeat { get; private set; } = 1;

        /// <summary>eval: how many runs go on at the same time.</summary>
        public int Jobs { get; private set; } = 1;

        /// <summary>eval: tasks graded with a build or tests run as a goal of that many rounds; 0: as one request.</summary>
        public int GoalRounds { get; private set; }

        /// <summary>--attempts: agent.goal.attempts for this run; 0: as set.</summary>
        public int Attempts { get; private set; }

        /// <summary>eval: a folder of transcripts from passed runs, for agent.similarExample.</summary>
        public string? Examples { get; private set; }

        /// <summary>eval: check the tasks themselves (unsolved fails, solution passes) without a model.</summary>
        public bool CheckTasks { get; private set; }

        /// <summary>eval: compare the two reports given as arguments instead of running tasks.</summary>
        public bool Compare { get; private set; }

        /// <summary>export-trajectories: only requests whose result a build, test, goal or eval check found right.</summary>
        public bool Passed { get; private set; }

        /// <summary>export-trajectories: the file to write.</summary>
        public string? Out { get; private set; }

        /// <summary>run: go on over several requests until every --check passes.</summary>
        public bool Goal { get; private set; }
        public bool Persistent { get; private set; }

        /// <summary>run --goal: the checks (see GoalChecks).</summary>
        public List<string> Checks { get; } = new();

        /// <summary>--add-dir: folders to open besides the repository (see AppHost.RunAddDir).</summary>
        public List<string> AddDirs { get; } = new();

        /// <summary>-c: continue the most recently used session.</summary>
        public bool Continue { get; private set; }

        /// <summary>-s: continue the session with this id (or a unique part of it).</summary>
        public string? SessionId { get; private set; }

        public string Prompt => string.Join(" ", Arguments).Trim();
        internal string UntrimmedPrompt => string.Join(" ", Arguments);

        public static CliOptions Parse(string[] args)
        {
            var o = new CliOptions();
            bool commandSet = false;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value.");
                switch (a)
                {
                    case "--root" or "-C": o.Root = Next(); break;
                    case "--add-dir": o.AddDirs.Add(Next()); break;
                    case "--config": o.ConfigPath = Next(); break;
                    case "--model" or "-m": o.Model = Next(); break;
                    case "--base-url": o.BaseUrl = Next(); break;
                    case "--plan": o.Plan = true; break;
                    case "--test": o.Test = true; break;
                    case "--yes" or "-y": o.Yes = true; break;
                    case "--max-steps": o.MaxSteps = int.TryParse(Next(), out var n) && n > 0 ? n : throw new ArgumentException("--max-steps needs a positive number."); break;
                    case "--filter": o.Filter = Next(); break;
                    case "--repeat": o.Repeat = int.TryParse(Next(), out var r) && r > 0 ? r : throw new ArgumentException("--repeat needs a positive number."); break;
                    case "--jobs": o.Jobs = int.TryParse(Next(), out var j) && j > 0 ? j : throw new ArgumentException("--jobs needs a positive number."); break;
                    case "--examples": o.Examples = Next(); break;
                    case "--goal-rounds": o.GoalRounds = int.TryParse(Next(), out var g) && g > 0 ? g : throw new ArgumentException("--goal-rounds needs a positive number."); break;
                    case "--attempts": o.Attempts = int.TryParse(Next(), out var t) && t > 0 ? t : throw new ArgumentException("--attempts needs a positive number."); break;
                    case "--goal": o.Goal = true; break;
                    case "--persistent": o.Persistent = true; break;
                    case "--check": o.Checks.Add(Next()); break;
                    case "--check-tasks": o.CheckTasks = true; break;
                    case "--passed": o.Passed = true; break;
                    case "--out": o.Out = Next(); break;
                    case "--compare": o.Compare = true; break;
                    case "--continue" or "-c": o.Continue = true; break;
                    case "--session" or "-s": o.SessionId = Next(); break;
                    case "--help" or "-h" or "/?": o.Command = "help"; commandSet = true; break;
                    case "--version": o.Command = "version"; commandSet = true; break;
                    case "--":
                        o.Arguments.AddRange(args.SubArray((i + 1)));
                        i = args.Length;
                        break;
                    default:
                        if (a.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Unknown option {a}. Run 'nexacoder help'.");
                        if (!commandSet && o.Arguments.Count == 0 && Commands.Contains(a))
                        {
                            o.Command = a.ToLowerInvariant();
                            commandSet = true;
                        }
                        else
                        {
                            o.Arguments.Add(a);
                        }

                        break;
                }
            }

            if (o.Persistent && (o.Command != "run" || !o.Goal)) throw new ArgumentException("--persistent requires run --goal and explicit checks.");
            return o;
        }

        public const string Usage = @"NexaCoder - a coding agent for local LLM servers (OpenAI-compatible /v1/chat/completions)

Usage:
  nexacoder [options] [first message]   interactive session in the current directory
  nexacoder run [options] ""<task>""      run one task and exit (exit code 0 when it completes)
  nexacoder ping                        check the server: list models, send a short request
  nexacoder toolcheck                   check whether the model makes tool calls correctly
  nexacoder imagecheck                  check whether the model sees pictures (llm.vision)
  nexacoder eval [tasks-dir]            score the model on the evaluation tasks: build, tests, changed files (0-100)
  nexacoder check [project] [--test]    show how the build/test tools build this repository and run them once
  nexacoder sdk-stdio -C <root> --base-url <url> --model <id>   native bounded integration (not ACP)
  nexacoder recipe check <file>         check a typed local recipe, with JSON evidence and no LLM or writes
  nexacoder recipe run-due <schedule>   explicitly run due one-shot local checks, record receipts
  nexacoder recipe run-event <schedule> <event>  explicitly run matching event checks
  nexacoder recipe preview <file>       validate an exact local TSV-to-CSV transform without creating output
  nexacoder recipe run <file>           create a new CSV with permission, hashes and a recovery receipt
  nexacoder worktree create <task-id>   create an explicitly approved independent Git task checkout
  nexacoder worktree status <task-id>   inspect a task checkout without merging or removing it
  nexacoder sessions                    list the saved sessions of this repository
  nexacoder projects                    show how the C# projects compile in memory (for find_references)
  nexacoder refs <name>|<file>:<line>   find the references of a C# symbol, as the find_references tool does
  nexacoder flow <Type.Method>          show what the code calls, what calls it, and its events, handlers and reflection
  nexacoder mcp                         start the configured MCP servers and list their tools
  nexacoder policy [file]               show the company policy of this PC (servers, folders, permissions), or check a policy file
  nexacoder export-trajectories [dirs]  write finished requests of the saved sessions and of passed eval runs as training data (JSONL)
  nexacoder init                        write a nexacoder.json template in the repository
  nexacoder help | version

Options:
  -C, --root <dir>       repository root (default: current directory)
      --add-dir <dir>    chat, run: open this folder too, such as a second project to compare with (repeatable)
      --config <file>    extra config file (after ~/.nexacoder/config.json and ./nexacoder.json)
  -m, --model <name>     model name sent to the server
      --base-url <url>   server URL including /v1, e.g. http://127.0.0.1:8080/v1
  -c, --continue         continue the most recently used session (chat or run)
  -s, --session <id>     continue a saved session; a unique part of the id is enough
      --plan             start in plan mode (read-only tools)
  -y, --yes              auto-approve ordinary edits/builds/tests; sensitive actions still ask
      --max-steps <n>    tool-loop step limit
      --filter <text>    eval: only tasks whose name contains <text>; check --test: only matching tests
      --repeat <n>       eval: run every task n times; the score uses the pass rate
      --jobs <n>         eval: n runs at the same time, for a server that handles requests in parallel (vLLM)
      --examples <dir>   eval: show the steps of a similar passed run from the transcripts in this folder (agent.similarExample)
      --goal-rounds <n>  eval: run tasks that are graded with a build or tests as a goal (build, test) of at most n rounds
      --check-tasks      eval: check the tasks without a model (unsolved must fail, solution/ must pass)
      --compare          eval --compare <a.json> <b.json>: compare two reports (pass rate, tokens, failure counters)
      --passed           export-trajectories: only requests with a passed build, test, goal or eval check
      --out <file>       export-trajectories: the file to write (default: .nexacoder/trajectories.jsonl)
      --goal             run: go on until every --check passes, at most agent.goal.maxRounds requests (exit code 0 when they pass)
      --persistent       run --goal: keep original cumulative limits across resumes, refuse interrupted checkpoints
      --check <check>    run --goal: build | test | ""test <filter>"" | ""run <command>"" | ""file <path> has <regex>"" | ""recipe <path> sha256 <digest>"" (repeatable)
      --attempts <n>     run --goal, eval: try n times in copies of the repository and take over the smallest change that passes (agent.goal.attempts)
      --test             check: run the tests instead of only building

In a session: /help /plan /build /undo /redo /revert /changes /diff /compact /new /sessions /resume /status /mcp /tools /add-dir /goal /agent /exit
Environment: NEXACODER_BASE_URL, NEXACODER_MODEL, NEXACODER_API_KEY, NEXACODER_CONTEXT_WINDOW,
             NEXACODER_USER_DIR (the folder of your own settings instead of ~/.nexacoder)";
    }
}
