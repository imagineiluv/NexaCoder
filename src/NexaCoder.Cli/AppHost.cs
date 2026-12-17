using System;
using System.Collections.Generic;
using System.IO;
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

        public static NexaConfig LoadConfig(CliOptions options, string root, List<string>? sources = null)
        {
            var config = NexaConfig.Load(root, options.ConfigPath, sources);
            if (options.Model is not null) config.Llm.Model = options.Model;
            if (options.BaseUrl is not null) config.Llm.BaseUrl = options.BaseUrl;
            if (options.MaxSteps is int steps) config.Agent.MaxSteps = steps;
            if (options.Yes) config.AutoApprove = true;
            return config;
        }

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
                Permissions = new PermissionEngine(config.Permissions, prompt, config.AutoApprove),
                Tracker = new FileTracker(),
                Backups = backups,
                Walker = walker,
            };

            var projectContext = ProjectScanner.BuildContext(root, walker);
            var promptBuilder = new SystemPromptBuilder(root, config, projectContext);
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
