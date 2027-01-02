using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaSwarmer.Core;

namespace NexaSwarmer.Worker
{
    internal sealed class RoleRunResult
    {
        public AgentRunResult Answer { get; set; } = null!;
        public long? PromptTokens { get; set; }
        public long? CompletionTokens { get; set; }
    }

    internal static class AgentRunner
    {
        // Each invocation runs in a fresh worker process. Never spin up Coder UI or reuse another agent session.
        public static async Task<RoleRunResult> RunAsync(ProjectProfile profile, Stage stage, string? secret, string worktree, string state, string prompt, bool edit, Func<string, Task<bool>> editable, CancellationToken ct)
        {
            var config = NexaConfig.Load(worktree);
            if (config.RequireOsIsolation || (edit && !CompanyPolicy.Current.AllowsAutoApprove))
                throw new InvalidOperationException("Current owner policy does not allow non-interactive execution.");
            config.Llm.ExtraBody = null;
            var model = profile.ModelFor(stage);
            var endpoint = new Uri(model.Endpoint);
            if (CompanyPolicy.Current.RefuseLlm(endpoint) != null || CompanyPolicy.Current.RefuseRoot(worktree) != null)
                throw new InvalidOperationException("Company policy rejected model or root.");
            config.Llm.BaseUrl = endpoint.AbsoluteUri;
            config.Llm.Model = model.Model;
            config.Llm.ApiKey = string.IsNullOrEmpty(model.ApiKeyEnvironment) ? null : secret;
            if (!string.IsNullOrEmpty(model.ApiKeyEnvironment) && string.IsNullOrEmpty(config.Llm.ApiKey))
                throw new InvalidOperationException("Configured model secret is unavailable.");
            config.Agent.MaxSteps = 40; config.Agent.RequestTimeoutSeconds = profile.StageTimeoutSeconds;
            config.Agent.FreshStarts = 0; config.Agent.Architect = "off"; config.Agent.Pipeline = "off";
            config.Llm.Vision = false; config.Llm.VisionModel = null; config.Llm.Escalation = null;
            config.Agent.Memory = false; config.Agent.Recipes = "off"; config.Agent.Skills = "off";
            config.Agent.AskForSkills = false; config.Agent.Router.Enabled = false; config.Agent.AutoUsing = false;
            config.Agent.AutoAddToProject = false; config.Agent.SemanticCheck = "off"; config.Build.Verify = "off";
            config.Build.Checks.Clear(); config.Build.RelatedTests = "off"; config.AutoApprove = false;
            var rules = config.Permissions.ToList();
            foreach (var action in new[] { "external_read", "external_directory", "command", "build", "test", "mcp", "mcp_start", "web", "screen", "screen_act" })
                rules.Add(new PermissionRule(action, "**", PermissionEffect.Deny) { RestrictsOnly = true });
            rules.Add(new PermissionRule("edit", "**", edit ? PermissionEffect.Allow : PermissionEffect.Deny));
            rules.Add(new PermissionRule("read", "**", PermissionEffect.Allow));
            var perms = new PermissionEngine(rules, null, false, config.DefaultPermissions, config.RequireOsIsolation, config.OwnerConfigPaths) { Root = worktree };
            var context = new ToolContext { Root = worktree, Config = config, Permissions = perms, Backups = new BackupStore(Path.Combine(state, "backups")),
                Tracker = new FileTracker(), Walker = new FileWalker(worktree) };
            var tools = new ToolRegistry().Add(new BoundTool(new ReadTool(), worktree, editable));
            if (edit) tools.Add(new BoundTool(new EditTool(), worktree, editable)).Add(new BoundTool(new WriteTool(), worktree, editable));
            // Disable implicit mention paths from untrusted prompt data and remote redirects.
            prompt = prompt.Replace("@", "＠"); // do not resolve implicit file attachments from task data
            using var llm = new OpenAiChatClient(config.Llm, new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }, forbidRedirects: true);
            var session = new AgentSession { Mode = edit ? AgentMode.Build : AgentMode.Plan };
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(worktree, config,
                "NexaSwarmer independent role. Use relative text paths only. No commands, network, MCP, arbitrary process or external paths. Never claim tests passed; controller verifies them."), session);
            var answer = await agent.RunAsync(prompt, NullAgentObserver.Instance, ct).ConfigureAwait(false);
            bool measured = session.LastUsage != null || session.TotalPromptTokens > 0 || session.TotalCompletionTokens > 0;
            return new RoleRunResult { Answer = answer, PromptTokens = measured ? session.TotalPromptTokens : (long?)null, CompletionTokens = measured ? session.TotalCompletionTokens : (long?)null };
        }

        internal static bool SafeFile(string relative, string root)
        {
            if (string.IsNullOrEmpty(relative) || relative.Length > 240 || Path.IsPathRooted(relative) ||
                relative.Any(c => char.IsControl(c) || c == ':' || c == '*' || c == '?' || c == '~')) return false;
            var parts = relative.Replace('\\', '/').Split('/');
            if (parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.StartsWith(".", StringComparison.Ordinal) ||
                p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal) ||
                p.IndexOf("secret", StringComparison.OrdinalIgnoreCase) >= 0 || p.IndexOf("credential", StringComparison.OrdinalIgnoreCase) >= 0 ||
                p.StartsWith("nexacoder.", StringComparison.OrdinalIgnoreCase))) return false;
            string ext = Path.GetExtension(relative).ToLowerInvariant();
            if (!new[] { ".cs", ".xaml", ".csproj", ".sln", ".props", ".targets", ".md", ".txt", ".json", ".yaml", ".yml", ".xml", ".sql", ".java", ".py", ".js", ".ts", ".html", ".css" }.Contains(ext)) return false;
            try
            {
                string full = PathUtil.Normalize(Path.Combine(root, relative));
                return PathUtil.IsUnder(root, full) && !Directory.Exists(full) && CompanyPolicy.Current.RefusePath(full, false) == null &&
                    (!File.Exists(full) || new FileInfo(full).Length <= 1024 * 1024);
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException) { return false; }
        }
        sealed class BoundTool : ITool
        {
            readonly ITool inner; readonly string root; readonly Func<string, Task<bool>> editable;
            public BoundTool(ITool inner, string root, Func<string, Task<bool>> editable) { this.inner = inner; this.root = root; this.editable = editable; }
            public string Name => inner.Name;
            public string Description => inner.Description + " Only workspace-relative text files.";
            public JsonObject Parameters => Name == "read" ? Schema.Object(("path", Schema.String("Relative file path"), true), ("offset", Schema.Integer("First line"), false), ("limit", Schema.Integer("Number of lines"), false)) : inner.Parameters;
            public bool IsReadOnly => inner.IsReadOnly;
            public string Summarize(ToolArgs args) => Name;
            public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken ct)
            {
                string path = args.GetString("path") ?? "";
                if (!SafeFile(path, root) || (!IsReadOnly && CompanyPolicy.Current.RefusePath(Path.Combine(root, path), true) != null) ||
                    (Name == "read" && args.Raw.Any(p => p.Key != "path" && p.Key != "offset" && p.Key != "limit")))
                    return ToolResult.Error("Swarm workspace boundary denied this operation.");
                if (!IsReadOnly && !await editable(path).ConfigureAwait(false)) return ToolResult.Error("Protected test/build path or ignored file; edit denied.");
                return await inner.ExecuteAsync(args, context, ct).ConfigureAwait(false);
            }
        }
    }
}
