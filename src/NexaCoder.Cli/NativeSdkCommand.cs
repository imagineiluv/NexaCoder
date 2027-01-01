using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    internal static class NativeSdkCommand
    {
        internal static bool IsReservedConfigName(string name) => new[] { "nexacoder.json", "nexacoder.yaml", "nexacoder.yml" }
            .Contains(name, StringComparer.OrdinalIgnoreCase);

        internal static void ValidateConfigLocations(string root, string? explicitConfig, string userFolder)
        {
            if (!PathUtil.IsSafePath(userFolder) || PathUtil.IsAtOrBelow(root, PathUtil.Normalize(userFolder)) ||
                explicitConfig != null && (PathUtil.IsAtOrBelow(root, PathUtil.Normalize(explicitConfig)) || !PathUtil.IsSafePath(explicitConfig)))
                throw new ArgumentException("SDK owner/explicit configuration must be outside the workspace and not an unsafe path.");
        }

        internal static void ApplyEndpoint(LlmOptions options, Uri endpoint, string model, string? sdkKey)
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var configured) ||
                !string.Equals(configured.AbsoluteUri.TrimEnd('/'), endpoint.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal))
                options.ApiKey = null;
            if (!string.IsNullOrEmpty(sdkKey)) options.ApiKey = sdkKey;
            options.BaseUrl = endpoint.AbsoluteUri;
            options.Model = model;
        }
        public static async Task<int> RunAsync(CliOptions options)
        {
            if (options.Arguments.Count != 0 || options.Yes || options.AddDirs.Count != 0 ||
                options.Continue || options.SessionId != null || options.Goal || options.Persistent)
                throw new ArgumentException("Native SDK accepts a fixed workspace, model and endpoint only; no auto-approval, resume, goals or added folders.");
            if (string.IsNullOrWhiteSpace(options.Root) || string.IsNullOrWhiteSpace(options.Model) ||
                !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("Use sdk-stdio -C <workspace> --base-url <explicit HTTP(S) endpoint> --model <model-id>.");
            var root = CliHost.ResolveRoot(options);
            if (!Directory.Exists(root) || !PathUtil.IsSafePath(root) || CompanyPolicy.Current.RefuseRoot(root) != null ||
                CompanyPolicy.Current.RefuseLlm(uri) != null)
                throw new ArgumentException("Workspace or model endpoint refused by path/company policy.");
            ValidateConfigLocations(root, options.ConfigPath, NexaConfig.UserFolder);
            var sources = new List<string>();
            var config = NexaConfig.Load(root, options.ConfigPath, sources, AppHost.AppConfigPath);
            foreach (var source in sources)
            {
                string full = PathUtil.Normalize(source);
                if (!PathUtil.IsSafePath(full) || PathUtil.IsAtOrBelow(root, full) && !IsReservedConfigName(Path.GetFileName(full)))
                    throw new ArgumentException("SDK configuration cannot be accessed as a workspace artifact.");
            }
            ApplyEndpoint(config.Llm, uri, options.Model!, Environment.GetEnvironmentVariable("NEXACODER_SDK_API_KEY"));
            // Raw extraBody may replace the negotiated model, messages or tool list.
            config.Llm.ExtraBody = null;
            var runner = new NativeSdkRunner(root, config, () =>
                new OpenAiChatClient(config.Llm, new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }, forbidRedirects: true));
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true), false, 4096, true);
                return await new NativeSdkSession(runner.RunAsync).ServeAsync(input, Console.Out, stop.Token).ConfigureAwait(false);
            }
            finally { Console.CancelKeyPress -= cancel; }
        }
    }

    /// <summary>Intentionally narrower than desktop/normal CLI. No generic invocation of tools or MCP.</summary>
    internal sealed class NativeSdkRunner
    {
        readonly string _root;
        readonly NexaConfig _config;
        readonly Func<ILlmClient> _makeModel;

        public NativeSdkRunner(string root, NexaConfig config, Func<ILlmClient> makeModel)
        {
            _root = PathUtil.Normalize(root);
            _config = config;
            _makeModel = makeModel;
            config.AutoApprove = false;
            config.Agent.MaxSteps = Math.Max(1, Math.Min(48, config.Agent.MaxSteps));
            config.Agent.FreshStarts = 0;
            config.Agent.EditVotes = 1;
            config.Agent.Architect = "off";
            config.Agent.Pipeline = "off";
            config.Agent.Memory = false;
            config.Agent.SimilarExample = false;
            config.Agent.Recipes = "off";
            config.Agent.Skills = "off";
            config.Agent.AskForSkills = false;
            config.Agent.Router.Enabled = false;
            config.Agent.AutoUsing = false;
            config.Agent.AutoAddToProject = false;
            config.Agent.SemanticCheck = "off";
            config.Agent.RevertWorseEdits = false;
            config.Build.Verify = "off";
            config.Build.Checks.Clear();
            config.Build.RelatedTests = "off";
            config.Llm.Vision = false;
            config.Llm.VisionModel = null;
            config.Llm.Escalation = null;
            config.Llm.MaxOutputTokens = Math.Max(1, Math.Min(8192, config.Llm.MaxOutputTokens));
        }

        public async Task<SdkWorkResult> RunAsync(SdkRequest request, IApprovalPrompt prompt, IAgentObserver observer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var session = new AgentSession { Mode = request.Mode };
            var backupDir = Path.Combine(_root, ".nexacoder", "sdk-backups", session.Id);
            if (!PathUtil.IsUnder(_root, backupDir) || CompanyPolicy.Current.RefusePath(backupDir, true) != null)
                throw new InvalidDataException("Unsafe SDK backup location.");
            var rules = _config.Permissions.ToList();
            foreach (var action in new[] { "external_read", "external_directory", "command", "build", "test", "mcp", "mcp_start", "web", "screen", "screen_act" })
                rules.Add(new PermissionRule(action, "**", PermissionEffect.Deny) { RestrictsOnly = true });
            rules.Add(new PermissionRule("edit", "**", request.Mode == AgentMode.Plan ? PermissionEffect.Deny : PermissionEffect.Ask) { RestrictsOnly = true });
            foreach (var name in new[] { ".git", ".nexacoder", "nexacoder.json", "nexacoder.yml", "nexacoder.yaml", "*~*" })
                foreach (var pattern in new[] { "**/" + name, "**/" + name + "/**" })
                    rules.Add(new PermissionRule("read", pattern, PermissionEffect.Deny) { RestrictsOnly = true });
            var permissions = new PermissionEngine(rules, prompt, false, _config.DefaultPermissions, _config.RequireOsIsolation, _config.OwnerConfigPaths) { Root = _root };
            var context = new ToolContext
            {
                Root = _root, Config = _config, Permissions = permissions, CompleteEditPreviewMaxChars = NativeSdkSession.MaxApprovalPreview,
                Backups = new BackupStore(backupDir), Tracker = new FileTracker(), Walker = new FileWalker(_root)
            };
            if (request.CheckOnly)
                return new SdkWorkResult(null, Array.Empty<SdkFileEvidence>(), permissions.Refusals,
                    await ExecutableRecipe.RunAsync(request.RecipePath!, context, ct, request.RecipeSha256).ConfigureAwait(false));

            // The standard agent expands @mentions and absolute Windows references before calling tools.
            // The native SDK permits only literal workspace-relative reads through the restricted tool.
            if (Mentions.Find(request.Prompt).Count != 0 || Regex.IsMatch(request.Prompt, @"(?<!\w)[A-Za-z]:[\\/]|\\\\"))
                throw new InvalidDataException("Native SDK run accepts relative paths as text, not implicit mentions or absolute attachments.");
            int boundaryRefusals = 0;
            Action refused = () => Interlocked.Increment(ref boundaryRefusals);
            var tools = new ToolRegistry().Add(new ScopedTool(new ReadTool(), refused));
            if (request.Mode == AgentMode.Build)
                tools.Add(new ScopedTool(new EditTool(), refused)).Add(new ScopedTool(new WriteTool(), refused));
            var model = _makeModel();
            AgentRunResult result;
            try
            {
                var agent = new CodingAgent(model, tools, context,
                    new SystemPromptBuilder(_root, _config,
                        "Native SDK: local relative text file paths only. Use only listed tools. No commands, processes, MCP, build, test or external paths. Report anything unverified."), session);
                result = await agent.RunAsync(request.Prompt, observer, ct).ConfigureAwait(false);
            }
            finally { (model as IDisposable)?.Dispose(); }
            var changes = context.Backups.Changes.GroupBy(c => c.Target, PathUtil.Comparer).Select(g =>
            {
                var first = g.First(); var last = g.Last();
                var rel = PathUtil.Relative(_root, last.Target);
                var readable = ScopedTool.IsAllowed(rel, context, out var full) && File.Exists(full);
                var current = readable ? BackupStore.Hash(full) : null;
                var before = first.Backup != null && PathUtil.IsUnder(backupDir, first.Backup) ? BackupStore.Hash(first.Backup) : null;
                return new SdkFileEvidence(rel, before, last.AfterHash, current,
                    readable && IsDigest(current), IsDigest(current) && string.Equals(current, last.AfterHash, StringComparison.Ordinal));
            }).ToArray();
            RecipeRunResult? recipe = null;
            if (request.RecipePath != null && !ct.IsCancellationRequested && result.Reason == AgentStopReason.Completed && !result.Refused && !result.ServerFailed)
                recipe = await ExecutableRecipe.RunAsync(request.RecipePath, context, ct, request.RecipeSha256).ConfigureAwait(false);
            return new SdkWorkResult(result, changes, permissions.Refusals + boundaryRefusals, recipe);
        }

        static bool IsDigest(string? hash) => hash != null && Regex.IsMatch(hash, @"\A[a-fA-F0-9]{64}\z");

        sealed class ScopedTool : ITool
        {
            static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
            { ".cs",".txt",".md",".json",".xml",".csv",".tsv",".yaml",".yml",".xaml",".csproj",".sln",".props",".targets",".config",".log",".sql",".html",".css",".js",".ts",".ps1",".py",".java",".ini" };
            static readonly Regex DeviceName = new(@"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            readonly ITool _inner;
            readonly Action _refused;
            public ScopedTool(ITool inner, Action refused) { _inner = inner; _refused = refused; }
            public string Name => _inner.Name;
            public string Description => Name == "read" ? "Read a literal relative workspace text file with line numbers; use offset and limit for ranges." : _inner.Description + " Only literal relative workspace text files.";
            public JsonObject Parameters => Name == "read" ? Schema.Object(("path", Schema.String("Relative text file path."), true), ("offset", Schema.Integer("First line (1-based)."), false), ("limit", Schema.Integer("Maximum lines."), false)) : _inner.Parameters;
            public bool IsReadOnly => _inner.IsReadOnly;
            public string Summarize(ToolArgs args) => Name;

            internal static bool IsAllowed(string rel, ToolContext context, out string full)
            {
                full = "";
                if (string.IsNullOrWhiteSpace(rel) || rel != rel.Trim() || rel.Length > 240 || rel.Any(c => char.IsControl(c) || c is '"' or '\'' or '`' or '~') || Path.IsPathRooted(rel) ||
                    rel.IndexOfAny(new[] { ':', '*', '?', '\0' }) >= 0) return false;
                var parts = rel.Replace('\\', '/').Split('/');
                if (parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.StartsWith("~", StringComparison.Ordinal) ||
                    p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal) ||
                    p.Equals(".git", StringComparison.OrdinalIgnoreCase) || p.Equals(".nexacoder", StringComparison.OrdinalIgnoreCase) ||
                    p.Equals("nexacoder.json", StringComparison.OrdinalIgnoreCase) || p.Equals("nexacoder.yaml", StringComparison.OrdinalIgnoreCase) ||
                    p.Equals("nexacoder.yml", StringComparison.OrdinalIgnoreCase) || DeviceName.IsMatch(p))) return false;
                if (!TextExtensions.Contains(Path.GetExtension(rel))) return false;
                try
                {
                    full = PathUtil.Normalize(Path.Combine(context.Root, rel));
                    return PathUtil.Comparer.Equals(full, context.ResolvePath(rel)) && PathUtil.IsUnder(context.Root, full) && CompanyPolicy.Current.RefusePath(full, false) == null && !Directory.Exists(full) &&
                        context.Permissions.CanProceedWithoutPrompt("read", PathUtil.Relative(context.Root, full)) &&
                        (!File.Exists(full) || new FileInfo(full).Length <= 1024 * 1024);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
            }

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsAllowed(args.GetString("path") ?? "", context, out var full))
                    return Refuse("SDK refused path or read permission.");
                if (Name == "read" && !File.Exists(full)) return Task.FromResult(new ToolResult("SDK file does not exist.", true));
                if (!IsReadOnly && CompanyPolicy.Current.RefusePath(full, true) != null) return Refuse("SDK edit refused by company policy.");
                if (!IsReadOnly && args.Raw.ToJsonString().Length > 65536)
                    return Refuse("SDK edit arguments exceed the size limit.");
                // Only text operations; never accept additional view modes or workbook/image data.
                if (Name == "read" && args.Raw.Any(p => p.Key != "path" && p.Key != "offset" && p.Key != "limit"))
                    return Refuse("SDK read accepts path, offset and limit only.");
                args.Raw["path"] = PathUtil.Relative(context.Root, full);
                return ExecuteCheckedAsync(args, context, ct);
            }

            Task<ToolResult> Refuse(string reason)
            {
                _refused();
                return Task.FromResult(new ToolResult(reason, true));
            }

            async Task<ToolResult> ExecuteCheckedAsync(ToolArgs args, ToolContext context, CancellationToken ct)
            {
                var result = await _inner.ExecuteAsync(args, context, ct).ConfigureAwait(false);
                if (result.IsError && result.Output.StartsWith("ERROR: Complete edit preview exceeds caller limit", StringComparison.Ordinal)) _refused();
                return result;
            }
        }
    }
}
