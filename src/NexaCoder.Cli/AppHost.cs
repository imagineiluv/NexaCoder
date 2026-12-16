using System;
using System.Collections.Generic;
using System.IO;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;

namespace NexaCoder.Cli
{
    /// <summary>Wires configuration, tools, permissions and the LLM client into an agent for one repository.</summary>
    internal sealed class AppHost : IDisposable
    {
        AppHost(string root, NexaConfig config, OpenAiChatClient llm, ToolContext context, CodingAgent agent, TranscriptLog log)
        {
            Root = root;
            Config = config;
            Llm = llm;
            Context = context;
            Agent = agent;
            Log = log;
        }

        public string Root { get; }
        public NexaConfig Config { get; }
        public OpenAiChatClient Llm { get; }
        public ToolContext Context { get; }
        public CodingAgent Agent { get; }
        public TranscriptLog Log { get; }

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

        public static AppHost Create(string root, NexaConfig config, IApprovalPrompt? prompt, AgentMode mode = AgentMode.Build)
        {
            if (config.Agent.FallbackCodePage is int codePage) TextFile.FallbackCodePage = codePage;

            var stateDir = StateDirectory.Ensure(root);
            var session = new AgentSession { Mode = mode };
            var walker = new FileWalker(root);
            var context = new ToolContext
            {
                Root = root,
                Config = config,
                Permissions = new PermissionEngine(config.Permissions, prompt, config.AutoApprove),
                Tracker = new FileTracker(),
                Backups = new BackupStore(Path.Combine(stateDir, "backups", session.Id)),
                Walker = walker,
            };

            var projectContext = ProjectScanner.BuildContext(root, walker);
            var promptBuilder = new SystemPromptBuilder(root, config, projectContext);
            var llm = new OpenAiChatClient(config.Llm);
            var log = new TranscriptLog(Path.Combine(stateDir, "sessions", session.Id + ".jsonl"));
            var agent = new CodingAgent(llm, StandardTools.Create(), context, promptBuilder, session, log);
            return new AppHost(root, config, llm, context, agent, log);
        }

        public void Dispose() => Llm.Dispose();
    }
}
