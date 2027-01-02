using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Hosting
{
    /// <summary>
    /// Wires configuration, tools, permissions and the LLM client into an agent for one repository.
    /// Shared by nexacoder.exe and nexacoder-desktop.exe, so both build the agent the same way.
    /// </summary>
    public sealed class AppHost : IDisposable
    {
        AppHost(string root, NexaConfig config, OpenAiChatClient llm, ToolContext context, CodingAgent agent, TranscriptLog log, SessionStore store, SavedSession? resumed, McpManager? mcp, ProjectInstructions instructions, ProjectMemory memory, WebTools web)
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
            Instructions = instructions;
            Memory = memory;
            Web = web;
        }

        public string Root { get; }
        public NexaConfig Config { get; }
        public OpenAiChatClient Llm { get; }

        /// <summary>The subagents of this session: those that run and ran, and starting one for the user.</summary>
        public SubagentHost Subagents { get; private set; } = null!;

        /// <summary>The model of agent.subagent.llm, or null when subagents use <see cref="Llm"/>.</summary>
        OpenAiChatClient? SubagentLlm { get; set; }

        /// <summary>The model of llm.escalation, or null.</summary>
        OpenAiChatClient? EscalationLlm { get; set; }

        /// <summary>The model of llm.visionModel, or null.</summary>
        OpenAiChatClient? VisionLlm { get; set; }
        public ToolContext Context { get; }
        public ClipboardTables ClipboardTables { get; private set; } = null!;
        public CodingAgent Agent { get; }
        public TranscriptLog Log { get; }
        public SessionStore Store { get; }

        /// <summary>AGENTS.md (the repository's and the user's), which the prompt carries and /remember writes to.</summary>
        public ProjectInstructions Instructions { get; }

        /// <summary>.nexacoder/memory.md, which the remember tool writes (when agent.memory is on) and /memory shows.</summary>
        public ProjectMemory Memory { get; }

        /// <summary>The MCP servers, shared by every session of this run (whoever started them disposes them).</summary>
        public McpManager? Mcp { get; }

        /// <summary>web_fetch and web_search, offered while Config.Web.Enabled is on.</summary>
        public WebTools Web { get; }

        /// <summary>The project wiki the agent reads (wiki_search, wiki_read), or null.</summary>
        public ProjectWiki? Wiki { get; private set; }

        /// <summary>The tools that read windows; there also while /computer is off.</summary>
        ScreenTools? Screen { get; set; }

        /// <summary>Problems found while starting the session, for the user (e.g. a wiki.path that does not exist).</summary>
        public List<string> Notices { get; } = new();

        /// <summary>The wiki in one line for /status.</summary>
        public string WikiStatus => Wiki is null ? (Config.Wiki.Enabled ? "none found (wiki.path sets one)" : "off (wiki.enabled)") : $"{Wiki.Display} ({Wiki.Pages.Count} pages)";

        /// <summary>The saved session this one continues, or null for a new session.</summary>
        public SavedSession? Resumed { get; }

        /// <summary>nexacoder.json (or .yaml) next to the program: settings for every repository on this PC (the least specific file).</summary>
        public static string AppConfigPath => NexaConfig.ExistingFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, NexaConfig.ProjectFileName));

        /// <summary>
        /// Loads the settings for <paramref name="root"/>. <paramref name="messages"/> receives the warnings, and, when there
        /// are no settings anywhere, where the template was created (or where to create one).
        /// </summary>
        /// <param name="baseUrl">The server URL given on the command line (then no file is needed), or null.</param>
        public static NexaConfig LoadConfig(string root, string? explicitPath, string? baseUrl, List<string> sources, List<string> messages)
        {
            var config = NexaConfig.Load(root, explicitPath, sources, AppConfigPath, baseUrl);
            foreach (var notice in config.Notices) messages.Add("Warning: " + notice);
            if (sources.Count == 0 && baseUrl is null && Environment.GetEnvironmentVariable("NEXACODER_BASE_URL") is null or "")
            {
                // No settings anywhere: leave a file to fill in where it is easy to find, next to the program.
                messages.Add(TryCreateAppConfig(AppConfigPath)
                    ? $"Created {AppConfigPath}: set llm.baseUrl and llm.model there ('nexacoder ping' lists the server's models)."
                    : $"No configuration found. Create {AppConfigPath} or {NexaConfig.UserConfigPath} with llm.baseUrl and llm.model (see nexacoder.example.json).");
            }

            return config;
        }

        public const string AppConfigTemplate = @"{
  // NexaCoder settings for every repository, read from the folder of nexacoder.exe.
  // ~/.nexacoder/config.json, then <repository>/nexacoder.json and NEXACODER_* variables override them.
  // Every option, with its default: nexacoder.example.json.
  ""llm"": {
    // The server URL including /v1. llama.cpp :8080, Ollama :11434, LM Studio :1234, vLLM :8000, SGLang :30000.
    ""baseUrl"": ""http://127.0.0.1:8080/v1"",
    // The server's API key, sent as ""Authorization: Bearer <key>"". null when the server needs none. A server started with
    // --api-key (vLLM, SGLang, llama-server) or a gateway needs it. ""${NAME}"" reads it from that environment variable.
    ""apiKey"": null,
    // The served model name: 'nexacoder ping' lists the server's models.
    ""model"": ""local"",
    // Must match the server's context size (llama-server -c, vLLM --max-model-len, SGLang --context-length).
    ""contextWindow"": 32768
  },
  // New installations ask before editing or running code. Auto-approve is an explicit opt-in for ordinary edits/builds/tests.
  ""autoApprove"": false,
  // Owner-controlled permissions. Raw commands, MCP and changes outside the opened folder (external_directory) ask by default;
  // reading files there (external_read) does not.
  ""defaultPermissions"": {
    ""edit"": ""ask"",
    ""command"": ""ask"",
    ""mcp"": ""ask"",
    ""external_directory"": ""ask"",
    ""external_read"": ""allow"",
    ""build"": ""ask"",
    ""test"": ""ask""
  }
}
";

        /// <summary>Writes <see cref="AppConfigTemplate"/> to <paramref name="path"/> unless it exists; false when the folder is read-only.</summary>
        public static bool TryCreateAppConfig(string path)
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

        /// <summary>The repository folder: <paramref name="root"/>, or the current directory when it is null.</summary>
        public static string ResolveRoot(string? root)
        {
            var full = PathUtil.Normalize(root ?? Directory.GetCurrentDirectory());
            if (!Directory.Exists(full)) throw new ArgumentException($"Directory not found: {full}");
            return full;
        }

        /// <summary>
        /// Creates the agent for a new session, or for a saved one when <paramref name="resumeId"/> is given.
        /// <paramref name="mode"/> null keeps the saved session's mode (new sessions start in build mode).
        /// </summary>
        public static AppHost Create(string root, NexaConfig config, IApprovalPrompt? prompt, AgentMode? mode = null, string? resumeId = null, McpManager? mcp = null, IEnumerable<string>? folders = null)
        {
            if (config.Agent.FallbackCodePage is int codePage) TextFile.FallbackCodePage = codePage;

            var stateDir = StateDirectory.Ensure(root);
            var store = SessionStore.ForRepository(root);
            var resumed = resumeId is null ? null : store.Load(resumeId);
            var session = resumed?.Session ?? new AgentSession();
            if (mode is AgentMode m && (resumed?.UncertainToolCalls ?? 0) == 0) session.Mode = m;
            foreach (var folder in folders ?? Enumerable.Empty<string>()) session.Folders.Add(folder);

            var backups = new BackupStore(Path.Combine(stateDir, "backups", session.Id));
            if (resumed is not null) backups.Restore(resumed.Undo);

            var walker = new FileWalker(root);
            var context = new ToolContext
            {
                Others = session.Folders,
                Root = root,
                Config = config,
                Permissions = new PermissionEngine(config.Permissions, prompt, config.AutoApprove, config.DefaultPermissions, config.RequireOsIsolation, config.OwnerConfigPaths) { Saved = new SavedApprovals(root, config.ApprovalsFile), Root = root },
                Tracker = new FileTracker(),
                Backups = backups,
                Walker = walker,
            };

            // What the model knows before its first tool call: the projects, the types in each folder, and the team's wiki.
            var wikiNotices = new List<string>();
            var wiki = ProjectWiki.Find(root, config.Wiki, wikiNotices);
            var projectContext = string.Join("\n", new[]
            {
                ProjectScanner.BuildProjectMap(root, walker, Math.Min(3000, config.Llm.ContextWindow / 6)),
                wiki?.PromptSection(config.Wiki.IndexChars) ?? "",
            }.Where(s => s.Length > 0));
            var memory = new ProjectMemory(root);
            var instructions = new ProjectInstructions(root, ProjectInstructions.UserFilePath, memory: config.Agent.Memory ? memory : null);
            Task<string> toolchain = config.RequireOsIsolation
                ? Task.FromResult(PermissionEngine.IsolationUnavailableReason)
                : (_toolchain ??= Task.Run(() => SystemPromptBuilder.DescribeToolchainAsync(config.Build, CancellationToken.None)));
            var typeMapChars = Math.Min(config.Agent.TypeMapChars, config.Llm.ContextWindow / 3);
            var typeMap = typeMapChars > 0 ? Task.Run(() => ProjectScanner.BuildTypeMap(root, new FileWalker(root), typeMapChars)) : null;
            var promptBuilder = new SystemPromptBuilder(root, config, projectContext, toolchain, instructions, typeMap) { Folders = session.Folders, Code = new CodeInReach(context) };
            var llm = new OpenAiChatClient(config.Llm);
            var log = new TranscriptLog(store.LogPathFor(session.Id));
            var index = new SymbolIndex();
            var workspace = new SemanticWorkspace();
            var tools = StandardTools.Create(index, workspace, () => config.Llm.ParallelToolCalls == false);
            var clipboardTables = new ClipboardTables();
            tools.AddProvider(clipboardTables);
            if (config.Agent.Memory) tools.Add(new RememberTool(memory));
            tools.Add(new TodoWriteTool(session));
            if (wiki is not null) tools.Add(new WikiSearchTool(wiki)).Add(new WikiReadTool(wiki));
            var skills = new Skills(root, walker, Skills.UserFolder);
            tools.AddProvider(new SkillTool(skills, config));
            var web = new WebTools(config);
            tools.AddProvider(web);
            var screen = new ScreenTools(config);
            tools.AddProvider(screen);
            if (mcp is not null) { tools.AddProvider(mcp); tools.Add(new AuthoringDiscoverTool(mcp)).Add(new AuthoringPreviewTool(mcp)); }
            tools.Hide(ModelProfile.For(config).WithoutTools);
            var subagentLlm = config.Agent.Subagent.Llm is { } other ? new OpenAiChatClient(config.Llm.With(other)) : null;
            var newLog = SubagentLogs(store, session);
            var runs = new SubagentRuns();
            var subagents = new SubagentRunner(subagentLlm ?? llm, tools, promptBuilder, session, newLog, subagentLlm?.Options) { Runs = runs };
            var places = new WorkPlaces(config, context.Permissions, prompt as ISubagentChooser);
            var ownAgents = new OwnAgents(root, OwnAgents.UserFolder);
            var subagentNotices = AddSubagents(tools, config, subagents, session, places, ownAgents);
            var agent = new CodingAgent(llm, tools, context, promptBuilder, session, log, store) { TestNamesForFile = TestWriter.MethodNames, TestSourceProof = TestWriter.ProvesTestSource };
            var escalationLlm = config.Llm.Escalation is { } stronger ? new OpenAiChatClient(config.Llm.With(stronger)) : null;
            if (escalationLlm is not null) agent.EscalateTo(escalationLlm, escalationLlm.Options);
            var visionLlm = config.Llm.ForPictures() is { } sees ? new OpenAiChatClient(sees) : null;
            if (visionLlm is not null) agent.Pictures = new PictureReader(visionLlm, visionLlm.Options.Model);
            agent.TryPictures = ct => PictureCheck.RunAsync(config.Llm, PictureCheck.NewNumber(), ct);
            var architect = Architect.Mode(config);
            if (architect is null) subagentNotices.Add($"agent.architect: '{config.Agent.Architect}' is not off, escalation or same; it is off.");
            else if (architect == "escalation" && escalationLlm is null) subagentNotices.Add("agent.architect is \"escalation\", but llm.escalation names no model; it is off.");
            else if (architect != "off") agent.Architect = new Architect(new SubagentRunner(architect == "same" ? llm : escalationLlm!, tools, promptBuilder, session, newLog, architect == "same" ? null : escalationLlm!.Options) { Runs = runs }, context);
            agent.GoalAttempts = new GoalAttempts(agent, (copy, settings, asking, id) =>
            {
                // MCP servers stay with the repository they were started for.
                var host = Create(copy, settings, asking, resumeId: id);
                return (host.Agent, host);
            });
            agent.Recipes = new Recipes(instructions, wiki);
            agent.Skills = skills;
            agent.NamedWindow = (request, token) => screen.NamedAsync(request, context, token);
            agent.CheckRemoved = (request, files, token) => AskedRemoval.FindAsync(context, request, files, token);
            agent.CheckLimits = (request, files, token) => CodeLimits.MissingAsync(context, index, request, files, token);
            agent.CheckCode = (request, files, token) => Task.Run(() => WrittenRows.Wrong(request, files, context.Display), token);
            agent.HideValue = (path, line, before) => TestValue.Hide(TextFile.Read(path).Text, line, before);
            agent.DescribeCode = CodeDigest.Of;
            agent.RelatedTests = token => CheckToolRunner.RelatedAsync(workspace, context, token);
            if (!string.Equals(config.Agent.SemanticCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
            {
                var xaml = new SemanticEditCheck(workspace);
                agent.CheckXaml = (files, token) => xaml.XamlAfterAsync(context, files, token);
                agent.CheckDesigner = (files, token) => xaml.DesignerGapsAsync(context, files, token);
                agent.CheckCompiles = (files, token) => xaml.CompileStatesAsync(context, files, token);
                agent.CheckCode = async (request, files, token) =>
                {
                    var found = await Task.Run(() => WrittenRows.Wrong(request, files, context.Display), token);
                    if (await Task.Run(() => NumberRange.Describe(files, context.Display), token) is { } range) found.Add((AgentStats.ReviewNumberRange, range));
                    if (await Task.Run(() => FormattedNumber.Describe(files, context.Display), token) is { } text) found.Add((AgentStats.ReviewFormattedNumber, text));
                    if (await Task.Run(() => TimeOfDay.Kept(request, files, context.Display), token) is { } time) found.Add((AgentStats.ReviewTimeOfDay, time));
                    if (await xaml.HalfWayAsync(context, request, files, token) is { } halfWay) found.Add((AgentStats.ReviewHalfWay, halfWay));
                    if (await xaml.CastsBackAsync(context, files, token) is { } cast) found.Add((AgentStats.ReviewCastBack, cast));
                    if (await xaml.NotTakenOutAsync(context, request, files, token) is { } left) found.Add((AgentStats.ReviewNotTakenOut, left));
                    if (await xaml.NeverCalledAsync(context, request, files, token) is { } unused) found.Add((AgentStats.ReviewNeverCalled, unused));
                    if (await xaml.UnboundRowsAsync(context, files, token) is { } unbound) found.Add((AgentStats.ReviewUnboundRow, unbound));
                    if (await xaml.UnaskedDigitsAsync(context, request, files, token) is { } digits) found.Add((AgentStats.ReviewDigits, digits));
                    if (await xaml.EmptyBodiesAsync(context, files, token) is { } empty) found.Add((AgentStats.ReviewEmptyBody, empty));
                    if (await xaml.FilterRefreshAsync(context, files, token) is { } filter) found.Add((AgentStats.ReviewNoRefresh, filter));
                    if (await xaml.RaisedNamesAsync(context, files, token) is { } raised) found.Add((AgentStats.ReviewRaisedName, raised));
                    if (await xaml.SilentPropertiesAsync(context, files, token) is { } silent) found.Add((AgentStats.ReviewSilentProperty, silent));
                    if (await xaml.OtherComparerAsync(context, files, token) is { } comparer) found.Add((AgentStats.ReviewOtherComparer, comparer));
                    if (await xaml.ObjectsAsTextAsync(context, files, token) is { } objects) found.Add((AgentStats.ReviewObjectAsText, objects));
                    return found;
                };
            }

            if (FixPipeline.Mode(config) is not { } pipeline) subagentNotices.Add($"agent.pipeline: '{config.Agent.Pipeline}' is not off or bugfix; it is off.");
            else if (pipeline != "off") agent.Pipeline = new FixPipeline(context, new CodeMap(context, index), () => instructions.Text);
            var examples = config.Agent.ExamplesFolder;
            if (examples is not null && CompanyPolicy.Current.RefusePath(Path.IsPathRooted(examples) ? examples : Path.GetFullPath(examples), write: false) is { } noExamples)
            {
                subagentNotices.Add("agent.examplesFolder: " + noExamples);
                examples = null;
            }

            if (config.Agent.SimilarExample) agent.Example = new SimilarExample(examples ?? store.Folder, session.Id);
            Equip(agent, context, index, workspace, null);
            subagents.Prepare = (child, childContext, run) =>
            {
                if (run.Kind.Base == SubagentKind.Explore) Equip(child, childContext, index, workspace, run);
            };

            // Web content read before the break is still in the conversation, and so is what a window of another program said.
            if (session.History.Any(m => m.Role == Roles.Tool && m.ToolName is "web_fetch" or "web_search")) context.Permissions.UntrustedInput = true;
            else if (session.History.Any(m => m.Role == Roles.Tool && ScreenTools.IsOne(m.ToolName))) context.Permissions.DistrustFrom("another program's window");

            // The model remembers reading files, but they may have changed; edits need a fresh read anyway.
            if (resumed is not null && session.History.Count > 0)
            {
                agent.AddNoteForNextTurn("This session was resumed after a break. Files may have changed since; read them again before editing them.");

                // Only of the last request: an older plan was left behind on purpose.
                if (session.PlanInUse)
                {
                    agent.AddNoteForNextTurn("Your todo list still had open items then:\n" + session.Todos.Render() + "\nIf the next request goes on with that work, write the list again with todo_write.");
                }
            }

            var host = new AppHost(root, config, llm, context, agent, log, store, resumed, mcp, instructions, memory, web) { ClipboardTables = clipboardTables, Wiki = wiki, Screen = screen, Subagents = new SubagentHost(agent, subagents, places) { Own = ownAgents }, SubagentLlm = subagentLlm, EscalationLlm = escalationLlm, VisionLlm = visionLlm };
            if (context.Permissions.Saved is { } saved && saved.All.Count == 0 && saved.Problem is { } unread) host.Notices.Add(unread + ". What you allowed always is asked about again.");
            host.Notices.AddRange(wikiNotices);
            host.Notices.AddRange(subagentNotices);
            return host;
        }

        /// <summary>
        /// Gives an agent what NexaCoder finds out itself for a question about code: where the names in it are, the code it is
        /// about, and a check of the answer. A subagent gets the same for its task, without the words that come with it.
        /// </summary>
        internal static void Equip(CodingAgent agent, ToolContext context, SymbolIndex index, SemanticWorkspace workspace, SubagentRun? run)
        {
            var config = context.Config;
            string About(string request) => run?.Question ?? request;
            if (config.Agent.LocateNames)
            {
                var locator = new RequestLocator(context, index, workspace);
                agent.Locate = (request, ct) => locator.LocateAsync(About(request), ct);
            }

            var checks = new List<Func<string, string, IReadOnlyCollection<string>, CancellationToken, Task<AnswerProblem?>>>();
            if (config.Agent.CheckMissing) checks.Add(new MissingClaims(context, index).CheckAsync);
            if (config.Agent.CodeFlow)
            {
                var flow = new CodeFlow(context, index) { Ask = agent.AskAsideAsync, RoomForAnswer = agent.RoomForAnswer };

                // Asked more, a subagent goes on from the code it read; following it again takes minutes on a slow server.
                agent.Follow = (request, notice, ct) => run is { HasSeenCode: true } && RequestLocator.IsSpokenOf(About(request), agent.Session.History)
                    ? Task.FromResult<FollowedCode?>(null)
                    : flow.FollowAsync(About(request), notice, ct);
                checks.Add(new UnreadCode(context, index, flow).CheckAsync);
                if (run is null) agent.LookAtAnswer = new AnswerNames(context, index) { Facts = () => flow.Facts }.LookAsync;
            }

            if (checks.Count == 0) return;
            agent.CheckAnswer = async (request, answer, changed, cancellationToken) =>
            {
                foreach (var check in checks) if (await check(About(request), answer, changed, cancellationToken) is { } problem) return problem;
                return null;
            };
        }

        /// <summary>A transcript for each subagent of a session, next to the session's own.</summary>
        static Func<TranscriptLog?> SubagentLogs(SessionStore store, AgentSession session)
        {
            int last = 0;
            return () =>
            {
                // The number is taken before the file is there: two subagents may start at the same time.
                int n;
                do n = Interlocked.Increment(ref last);
                while (File.Exists(store.LogPathFor($"{session.Id}.sub-{n}")));
                return new TranscriptLog(store.LogPathFor($"{session.Id}.sub-{n}"));
            };
        }

        /// <summary>Adds the subagent tool when it is turned on. Returns what is wrong with its settings.</summary>
        static List<string> AddSubagents(ToolRegistry tools, NexaConfig config, SubagentRunner runner, AgentSession session, WorkPlaces places, OwnAgents ownAgents)
        {
            var own = ownAgents.Read(out var problems);
            var notices = problems.ToList();
            var options = config.Agent.Subagent;
            if (WorkPlaces.Setting(options.Offer) is null) notices.Add($"agent.subagent.offer: '{options.Offer}' is not {WorkPlaces.Ask}, {WorkPlaces.Here} or {WorkPlaces.Subagent}; you are asked.");
            if (!options.Enabled || WorkPlaces.Setting(options.Offer) == WorkPlaces.Here) return notices;
            foreach (var name in SubagentKind.Unknown(options, own)) notices.Add($"agent.subagent.kinds: there is no kind '{name}' ({SubagentKind.Names}).");
            if (SubagentKind.Allowed(config, own).Count == 0)
            {
                notices.Add("agent.subagent is on, but no kind in agent.subagent.kinds can be used with this model; the subagent tool is off.");
                return notices;
            }

            tools.Add(new SubagentTool(runner, session, config, places, own));
            return notices;
        }

        /// <summary>
        /// Finds the session to continue: <paramref name="sessionId"/> is an id or a unique part of one, and
        /// <paramref name="continueLatest"/> takes the most recently used session. Null when neither is given.
        /// </summary>
        public static string? ResumeId(string root, string? sessionId, bool continueLatest)
        {
            if (sessionId is null && !continueLatest) return null;
            var store = SessionStore.ForRepository(root);
            if (sessionId is not null)
            {
                return store.Resolve(sessionId, out var problem) ?? throw new ArgumentException(problem);
            }

            return store.Latest() ?? throw new ArgumentException($"There is no saved session to continue in {root}.");
        }

        /// <summary>
        /// "/permissions forget 1" (or "forget all") asks again about what an "Always" allowed; "/permissions edit allow" changes a
        /// default until the program ends. Returns what to tell the user, and whether it worked.
        /// </summary>
        public (string Text, bool Ok) ChangePermissions(string argument)
        {
            const string usage = "Usage: /permissions, /permissions forget <number|all>, /permissions <action> <allow|ask|deny>, /permissions auto <on|off>";
            var engine = Context.Permissions;
            var words = argument.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 2) return (usage, false);
            if (words[0].Equals("forget", StringComparison.OrdinalIgnoreCase))
            {
                var approvals = engine.Approvals;
                if (approvals.Count == 0) return ("Nothing is always allowed in this project.", false);
                bool all = words[1].Equals("all", StringComparison.OrdinalIgnoreCase);
                if (!all && (!int.TryParse(words[1], out var number) || number < 1 || number > approvals.Count))
                {
                    return ($"Which one? /permissions numbers them 1 to {approvals.Count}; /permissions forget all takes every one.", false);
                }

                IReadOnlyList<Approval> gone = all ? approvals : new[] { approvals[int.Parse(words[1], CultureInfo.InvariantCulture) - 1] };
                if (!engine.Forget(gone)) return (engine.Saved?.Problem ?? "The file could not be changed.", false);
                return (all ? $"All {gone.Count} are asked about again." : $"Asked about again: {gone[0].Text}", true);
            }

            var action = PermissionEngine.NormalizeAction(words[0]);
            var effect = words[1].ToLowerInvariant() switch
            {
                "allow" => PermissionEffect.Allow,
                "ask" => PermissionEffect.Ask,
                "deny" => PermissionEffect.Deny,
                _ => (PermissionEffect?)null,
            };
            if (action is null) return (PermissionEngine.UnknownActionMessage(words[0]), false);
            if (effect is not PermissionEffect value) return ("Use allow, ask or deny.", false);
            engine.SetDefault(action, value);
            Config.DefaultPermissions[action] = value;
            var name = value.ToString().ToLowerInvariant();
            return ($"{action}: {name} until you quit. To keep it, put \"defaultPermissions\": {{ \"{action}\": \"{name}\" }} in nexacoder.json next to nexacoder.exe.", true);
        }

        /// <summary>
        /// /add-dir: opens a folder besides the repository, for this session ("remove" closes it); alone it lists them. Returns
        /// what to tell the user, and whether it worked.
        /// </summary>
        public (string Text, bool Ok) RunAddDir(string argument)
        {
            var folders = Context.Others;
            var text = argument.Trim();
            string Listed() => folders.Added.Count == 0 ? "No other folder is open." : "Also open: " + string.Join(", ", folders.Added);
            if (text.Length == 0) return (Listed() + " /add-dir <folder> opens one, /add-dir remove <folder> closes it.", true);
            try
            {
                const string remove = "remove";
                if (text.Equals(remove, StringComparison.OrdinalIgnoreCase) || text.StartsWith(remove + " ", StringComparison.OrdinalIgnoreCase))
                {
                    var which = text.Substring(remove.Length).Trim().Trim('"');
                    var match = which.Length == 0 ? null : folders.Added.FirstOrDefault(f => f.Equals(Context.ResolvePath(which), PathUtil.Comparison) || Path.GetFileName(f).Equals(which, PathUtil.Comparison));
                    if (match is null) return ($"Which one? {Listed()}", false);
                    folders.Remove(match);
                    Agent.Checkpoint();
                    return ($"{match} is closed: the agent does not look there any more.", true);
                }

                var path = Context.ResolvePath(text);
                var beside = Path.GetDirectoryName(Root) is { } parent ? PathUtil.Normalize(Path.Combine(parent, text.Trim('"'))) : path;
                if (!Directory.Exists(path) && Directory.Exists(beside)) path = beside;
                if (!Directory.Exists(path)) return ($"There is no folder {path}.", false);
                if (Context.IsInsideRoot(path)) return ($"{path} is in the opened folder: the agent sees it already.", false);
                if (PathUtil.IsUnder(path, Root)) return ($"{path} is around the opened folder. Open that folder instead, to work in all of it.", false);
                if (path.Length <= 3) return ($"{path} is a whole drive. Choose the folder of the project.", false);
                if (Context.Permissions.Evaluate(PermissionEngine.ExternalReadAction, PathUtil.ToSlash(path)) == PermissionEffect.Deny) return (Context.Permissions.WhyDenied(PermissionEngine.ExternalReadAction, PathUtil.ToSlash(path)), false);
                if (!folders.Add(path)) return ($"{path} is open already.", true);
                Agent.Checkpoint();
                return ($"{path} is open too: the agent reads, searches and compares there without asking. Changing files there is asked about as before.", true);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return ($"'{text}' is not a path: {ex.Message}", false);
            }
        }

        /// <summary>The short label of a tool call, as the agent shows it while running ("read src/A.cs"), for saved history.</summary>
        public string Describe(ToolCall call)
        {
            var tool = Agent.Tools.Find(call.Name);
            if (tool is null) return call.Name;
            try
            {
                return tool.Summarize(new ToolArgs(CodingAgent.ParseArguments(call.Arguments)));
            }
            catch (Exception)
            {
                return call.Name;
            }
        }

        public void Dispose()
        {
            ClipboardTables.Close();
            Llm.Dispose();
            SubagentLlm?.Dispose();
            EscalationLlm?.Dispose();
            VisionLlm?.Dispose();
            Web.Dispose();
            Screen?.Dispose();
        }
    }
}
