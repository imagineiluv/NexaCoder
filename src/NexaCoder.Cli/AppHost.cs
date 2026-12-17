using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;

namespace NexaCoder.Cli
{
    /// <summary>Wires configuration, tools, permissions and the LLM client into an agent for one repository.</summary>
    internal sealed class AppHost : IDisposable
    {
        AppHost(string root, NexaConfig config, OpenAiChatClient llm, ToolContext context, CodingAgent agent, TranscriptLog log, SessionStore store, SavedSession? resumed, McpManager? mcp)
        {
            Mcp = mcp;
            Root = root;
            Config = config;
            Llm = llm;
            Context = context;
            Agent = agent;
            Log = log;
            Store = store;
            Resumed = resumed;
        }

        public string Root { get; }
        public NexaConfig Config { get; }
        public OpenAiChatClient Llm { get; }
        public ToolContext Context { get; }
        public CodingAgent Agent { get; }
        public TranscriptLog Log { get; }
        public SessionStore Store { get; }

        /// <summary>The MCP servers, shared by every session of this run (the chat loop owns and disposes them).</summary>
        public McpManager? Mcp { get; }

        /// <summary>The saved session this one continues, or null for a new session.</summary>
        public SavedSession? Resumed { get; }

        /// <summary>nexacoder.json next to nexacoder.exe: settings for every repository on this PC (the least specific file).</summary>
        public static string AppConfigPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, NexaConfig.ProjectFileName);

        public static NexaConfig LoadConfig(CliOptions options, string root, List<string>? sources = null)
        {
            sources ??= new List<string>();
            var config = NexaConfig.Load(root, options.ConfigPath, sources, AppConfigPath);
            foreach (var notice in config.Notices) Console.Error.WriteLine("Warning: " + notice);
            if (sources.Count == 0 && options.BaseUrl is null && Environment.GetEnvironmentVariable("NEXACODER_BASE_URL") is null or "")
            {
                // No settings anywhere: leave a file to fill in where it is easy to find, next to the program.
                Console.Error.WriteLine(TryCreateAppConfig(AppConfigPath)
                    ? $"Created {AppConfigPath}: set llm.baseUrl and llm.model there ('nexacoder ping' lists the server's models)."
                    : $"No configuration found. Create {AppConfigPath} or {NexaConfig.UserConfigPath} with llm.baseUrl and llm.model (see nexacoder.example.json).");
            }

            if (options.Model is not null) config.Llm.Model = options.Model;
            if (options.BaseUrl is not null) config.Llm.BaseUrl = options.BaseUrl;
            if (options.MaxSteps is int steps) config.Agent.MaxSteps = steps;
            if (options.Yes) config.AutoApprove = true;
            return config;
        }

        internal const string AppConfigTemplate = @"{
  // NexaCoder settings for every repository, read from the folder of nexacoder.exe.
  // ~/.nexacoder/config.json, then <repository>/nexacoder.json and NEXACODER_* variables override them.
  // Every option, with its default: nexacoder.example.json.
  ""llm"": {
    // The server URL including /v1. llama.cpp :8080, Ollama :11434, LM Studio :1234, vLLM :8000, SGLang :30000.
    ""baseUrl"": ""http://127.0.0.1:8080/v1"",
    // The served model name: 'nexacoder ping' lists the server's models.
    ""model"": ""local"",
    // Must match the server's context size (llama-server -c, vLLM --max-model-len, SGLang --context-length).
    ""contextWindow"": 32768
  },
  // Allow everything without asking: edits, commands, MCP tools (deny rules and the .git protection still apply).
  // Set it to false to approve each edit and command; /permissions auto on|off switches it in chat.
  ""autoApprove"": true,
  // What each action does when autoApprove is false: allow, ask (approve each time) or deny, per action:
  // read, edit, command, mcp, external_directory, build, test. In chat, /permissions shows and changes them.
  ""defaultPermissions"": {
    ""edit"": ""allow"",
    ""command"": ""allow"",
    ""mcp"": ""allow"",
    ""external_directory"": ""allow""
  }
}
";

        /// <summary>Writes <see cref="AppConfigTemplate"/> to <paramref name="path"/> unless it exists; false when the folder is read-only.</summary>
        internal static bool TryCreateAppConfig(string path)
        {
            try
            {
                if (File.Exists(path)) return false;
                File.WriteAllText(path, AppConfigTemplate.Replace("\r\n", "\n").Replace("\n", Environment.NewLine), new System.Text.UTF8Encoding(false));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }

        /// <summary>What this PC builds with, for the prompt: looked up once per run, while the user types the first request.</summary>
        static Task<string>? _toolchain;

        public static string ResolveRoot(CliOptions options)
        {
            var root = PathUtil.Normalize(options.Root ?? Directory.GetCurrentDirectory());
            if (!Directory.Exists(root)) throw new ArgumentException($"Directory not found: {root}");
            return root;
        }

        /// <summary>
        /// Creates the agent for a new session, or for a saved one when <paramref name="resumeId"/> is given.
        /// <paramref name="mode"/> null keeps the saved session's mode (new sessions start in build mode).
        /// </summary>
        public static AppHost Create(string root, NexaConfig config, IApprovalPrompt? prompt, AgentMode? mode = null, string? resumeId = null, McpManager? mcp = null)
        {
            if (config.Agent.FallbackCodePage is int codePage) TextFile.FallbackCodePage = codePage;

            var stateDir = StateDirectory.Ensure(root);
            var store = SessionStore.ForRepository(root);
            var resumed = resumeId is null ? null : store.Load(resumeId);
            var session = resumed?.Session ?? new AgentSession();
            if (mode is AgentMode m) session.Mode = m;

            var backups = new BackupStore(Path.Combine(stateDir, "backups", session.Id));
            if (resumed is not null) backups.Restore(resumed.Undo);

            var walker = new FileWalker(root);
            var context = new ToolContext
            {
                Root = root,
                Config = config,
                Permissions = new PermissionEngine(config.Permissions, prompt, config.AutoApprove, config.DefaultPermissions),
                Tracker = new FileTracker(),
                Backups = backups,
                Walker = walker,
            };

            var projectContext = ProjectScanner.BuildContext(root, walker);
            _toolchain ??= Task.Run(() => SystemPromptBuilder.DescribeToolchainAsync(config.Build, CancellationToken.None));
            var promptBuilder = new SystemPromptBuilder(root, config, projectContext, _toolchain);
            var llm = new OpenAiChatClient(config.Llm);
            var log = new TranscriptLog(store.LogPathFor(session.Id));
            var tools = StandardTools.Create();
            if (mcp is not null) tools.AddProvider(mcp);
            var agent = new CodingAgent(llm, tools, context, promptBuilder, session, log, store);

            // The model remembers reading files, but they may have changed; edits need a fresh read anyway.
            if (resumed is not null && session.History.Count > 0)
            {
                agent.AddNoteForNextTurn("This session was resumed after a break. Files may have changed since; read them again before editing them.");
            }

            return new AppHost(root, config, llm, context, agent, log, store, resumed, mcp);
        }

        /// <summary>Finds the session to continue: -c is the most recently used one, -s takes an id or part of one.</summary>
        public static string? ResumeId(CliOptions options, string root)
        {
            if (options.SessionId is null && !options.Continue) return null;
            var store = SessionStore.ForRepository(root);
            if (options.SessionId is not null)
            {
                return store.Resolve(options.SessionId, out var problem) ?? throw new ArgumentException(problem);
            }

            return store.Latest() ?? throw new ArgumentException($"There is no saved session to continue in {root}.");
        }

        public void Dispose() => Llm.Dispose();
    }
}
