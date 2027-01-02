using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Text;
using NexaCoder.Tools.CSharp;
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
        public static async Task<RoleRunResult> RunAsync(ProjectProfile profile, Stage stage, string? secret, string worktree, string state, string prompt, bool edit, Func<string, Task<bool>> editable, CancellationToken ct, string[] inventory, StageBudget budget)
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
            var tuning = profile.TuningFor(stage);
            if (budget.StepsRemaining <= 0) throw new InvalidOperationException("Configured total stage steps exhausted.");
            config.Agent.MaxSteps = Math.Min(tuning.MaxSteps!.Value, budget.StepsRemaining); config.Agent.RequestTimeoutSeconds = profile.StageTimeoutSeconds;
            config.Llm.ContextWindow = tuning.ContextWindow!.Value; config.Llm.MaxOutputTokens = tuning.MaxOutputTokens!.Value;
            config.Llm.ReasoningEffort = tuning.ReasoningEffort == "none" ? null : tuning.ReasoningEffort;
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
            var tools = new ToolRegistry().Add(new BoundTool(new ReadTool(), worktree, editable))
                .Add(new InventoryTool(worktree, inventory, false)).Add(new InventoryTool(worktree, inventory, true));
            if (edit) tools.Add(new BoundTool(new EditTool(), worktree, editable)).Add(new BoundTool(new WriteTool(), worktree, editable));
            // Disable implicit mention paths from untrusted prompt data and remote redirects.
            prompt = prompt.Replace("@", "＠"); // do not resolve implicit file attachments from task data
            using var llm = new OpenAiChatClient(config.Llm, new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }, forbidRedirects: true);
            var session = new AgentSession { Mode = edit ? AgentMode.Build : AgentMode.Plan };
            var agent = new CodingAgent(new BudgetClient(llm, budget, tuning.MaxOutputTokens!.Value), tools, context, new SystemPromptBuilder(worktree, config,
                "NexaSwarmer independent role. Use relative text paths only. No commands, network, MCP, arbitrary process or external paths. Never claim tests passed; controller verifies them."), session);
            ProgressObserver.Current?.BeginSegment(worktree, inventory);
            var answer = await agent.RunAsync(prompt, (IAgentObserver?)ProgressObserver.Current ?? NullAgentObserver.Instance, ct).ConfigureAwait(false);
            budget.ChargeSteps(answer.Steps);
            bool measured = session.LastUsage != null || session.TotalPromptTokens > 0 || session.TotalCompletionTokens > 0;
            return new RoleRunResult { Answer = answer, PromptTokens = measured ? session.TotalPromptTokens : (long?)null, CompletionTokens = measured ? session.TotalCompletionTokens : (long?)null };
        }

        // Scope is all tracked, policy-approved files, not a potentially truncated prompt listing.
        sealed class InventoryTool : ITool
        {
            readonly string root;
            readonly string[] inventory;
            readonly bool symbols;
            public InventoryTool(string root, string[] inventory, bool symbols) { this.root = root; this.inventory = inventory; this.symbols = symbols; }
            public string Name => symbols ? "find_symbol" : "list_files";
            public string Description => symbols ? "Find C# declarations using Roslyn in a page of tracked files; continue with next offset until complete." :
                "List tracked workspace-relative source files; filter by path substring and use next offset to continue.";
            public bool IsReadOnly => true;
            public JsonObject Parameters => Schema.Object(("query", Schema.String("Symbol or relative path substring; empty lists files."), symbols),
                ("offset", Schema.Integer("Zero-based offset in filtered inventory."), false));
            public string Summarize(ToolArgs args) => Name;
            public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken ct)
            {
                if (args.Raw.Any(p => p.Key != "query" && p.Key != "offset")) return ToolResult.Error("Invalid inventory argument.");
                var query = args.GetString("query") ?? "";
                var offset = args.GetInt("offset") ?? 0;
                if (query.Length > 200 || query.Any(char.IsControl) || offset < 0 || (symbols && string.IsNullOrWhiteSpace(query)))
                    return ToolResult.Error("Invalid inventory query or offset.");
                var files = inventory.Where(f => symbols ? f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    : f.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                if (offset > files.Length) return ToolResult.Error("Inventory offset is outside the result.");
                var output = new StringBuilder();
                int skipped = 0, next = offset;
                // Bound each response by both page cardinality and rendered characters. Per-file authorization is required.
                for (; next < files.Length && next < offset + (symbols ? 24 : 100); next++)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = files[next];
                    if (!SafeFile(path, root)) { skipped++; continue; }
                    string full = PathUtil.Normalize(Path.Combine(root, path));
                    if (!File.Exists(full) || await context.AuthorizeAsync("read", full, "Inspect tracked source", null, ct) != null) { skipped++; continue; }
                    string line = path;
                    if (symbols)
                    {
                        // Single-file refresh prevents unbounded search, external projects, and Roslyn parallel fan-out.
                        var index = new SymbolIndex();
                        index.Refresh(new[] { full }, 1024 * 1024, ct);
                        if (index.FileCount != 1) { skipped++; continue; }
                        var hits = index.Search(new[] { full }, query, null, 21);
                        if (hits.Count == 0) continue;
                        line = string.Join("\n", hits.Take(20).Select(h => path + ":" + h.Entry.Line + " " + h.Entry.Kind + " " + h.Entry.Signature));
                        if (hits.Count > 20) line += "\nMore declarations in this file; use a narrower query or read the file.";
                    }
                    if (line.Length > 2000) line = path + " (too many declarations; read file or narrow query)";
                    if (output.Length + line.Length > 3000 && next > offset) break;
                    output.AppendLine(line);
                }
                return ToolResult.Ok(output.ToString() + "\nScanned " + next + "/" + files.Length +
                    "; skipped in page: " + skipped + (next < files.Length ? "; next offset: " + next : "; complete"));
            }
        }

        // An estimate/reservation budget, not a billing guarantee: hidden provider retry and tokenizer costs may differ.
        internal sealed class StageBudget
        {
            public long Remaining { get; private set; }
            public int StepsRemaining { get; private set; }
            public StageBudget(int tokens, int steps) { Remaining = tokens; StepsRemaining = steps; }
            public void ChargeSteps(int steps) { StepsRemaining -= Math.Max(1, steps); if (StepsRemaining < 0) throw new InvalidOperationException("Stage step budget exceeded."); }
            public bool Reserve(long cost)
            {
                if (cost <= 0 || cost > Remaining) return false;
                Remaining -= cost; return true;
            }
        }

        sealed class BudgetClient : ILlmClient
        {
            readonly ILlmClient inner; readonly StageBudget budget; readonly int limit;
            public BudgetClient(ILlmClient inner, StageBudget budget, int limit) { this.inner = inner; this.budget = budget; this.limit = limit; }
            public async Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken ct)
            {
                long estimated = (long)TokenEstimator.Estimate(request.Messages) + TokenEstimator.Estimate(request.Tools);
                int max = Math.Min(limit, request.MaxTokens ?? limit);
                long cost = estimated + max;
                if (!budget.Reserve(cost)) throw new InvalidOperationException("Configured stage token reservation exhausted.");
                var capped = new ChatRequest { Messages = request.Messages, Tools = request.Tools, MaxTokens = max,
                    KnownToolNames = request.KnownToolNames, RequireTool = request.RequireTool, RequiredToolName = request.RequiredToolName,
                    Varied = request.Varied, ThinkLess = request.ThinkLess, JsonSchema = request.JsonSchema };
                var response = await inner.CompleteAsync(capped, observer, ct);
                // Reported billable usage exceeding reservation is charged too. Do not accept result if the budget is crossed.
                if (response.Usage != null && (long)response.Usage.PromptTokens + response.Usage.CompletionTokens > cost &&
                    !budget.Reserve((long)response.Usage.PromptTokens + response.Usage.CompletionTokens - cost))
                    throw new InvalidOperationException("Configured stage token budget exceeded by reported usage.");
                return response;
            }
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
