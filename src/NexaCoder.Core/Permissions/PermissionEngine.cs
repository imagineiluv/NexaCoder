using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Permissions
{
    public enum PermissionEffect
    {
        Allow,
        Ask,
        Deny,
    }

    /// <summary>
    /// A rule matches an action (read, edit, external_directory, build, test, command, mcp, web) and a resource as globs.
    /// For "command" the resource is the command line and "*" matches any text, e.g. "git status*"; for "web" it is the
    /// host, e.g. "*.microsoft.com", or "search" for web_search.
    /// </summary>
    public sealed class PermissionRule
    {
        public PermissionRule() { }

        public PermissionRule(string action, string path, PermissionEffect effect)
        {
            Action = action;
            Path = path;
            Effect = effect;
        }

        public string Action { get; set; } = "*";
        public string Path { get; set; } = "**";
        public PermissionEffect Effect { get; set; } = PermissionEffect.Ask;

        /// <summary>A repository rule can only narrow the owner's permission, never grant it.</summary>
        public bool RestrictsOnly { get; set; }
    }

    public sealed record PermissionRequest(string Action, string Resource, string Title, string? Preview)
    {
        /// <summary>Optional exact context, e.g. the command working directory.</summary>
        public string? Scope { get; init; }

        /// <summary>How long "Always" holds for it; the engine fills it in before it asks.</summary>
        public RememberApproval Remember { get; init; }

        /// <summary>It is about something that is gone afterwards, such as a copy of the project: "Always" is for the session.</summary>
        public bool Passing { get; init; }

        /// <summary>It can do what cannot be taken back, such as starting a machine: the user is asked each time, whatever a rule or an "Always" says.</summary>
        public bool EveryTime { get; init; }
    }

    /// <summary>Bounded redacted evidence: command text, preview, paths and tool output are not retained here.</summary>
    public sealed record PermissionAudit(DateTime AtUtc, string Action, string ResourceHash, string Event, string Outcome);

    public enum ApprovalAnswer
    {
        Yes,
        Always,
        No,
    }

    public sealed record ApprovalDecision(ApprovalAnswer Answer, string? Feedback = null);

    public interface IApprovalPrompt
    {
        Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken);
    }

    public sealed record PermissionResult(bool Allowed, string? Reason)
    {
        public static readonly PermissionResult Granted = new(true, null);
        public static PermissionResult Refused(string reason) => new(false, reason);
    }

    /// <summary>
    /// Evaluates rules in order (deny first, then owner rules and repository restrictions, default ask). "Always" answers allow the action (for commands:
    /// that exact command line) from then on, with <see cref="Saved"/> also in later sessions, but never override a deny rule.
    /// </summary>
    public sealed class PermissionEngine
    {
        public const string CommandAction = "command";

        /// <summary>Calling a tool of an MCP server; the resource is "server/tool".</summary>
        public const string McpAction = "mcp";

        /// <summary>Starting an MCP server that the repository's nexacoder.json defines; the resource is its name.</summary>
        public const string McpStartAction = "mcp_start";

        /// <summary>
        /// web_fetch and web_search; the resource is the host, or "search". Auto-approve does not cover it: what leaves the PC
        /// is asked about unless a rule, web.allowDomains or an "Always" for that host allows it.
        /// </summary>
        public const string WebAction = "web";

        /// <summary>Reading a window of another program (/computer); the resource is the program's file name, or "windows" for the list of the open ones.</summary>
        public const string ScreenAction = "screen";

        /// <summary>Pressing and filling in the controls of a window of another program; the resource is the program's file name.</summary>
        public const string ScreenActAction = "screen_act";

        /// <summary>
        /// Reading a file outside the opened folder: allowed unless something says otherwise. Rules for external_directory, which
        /// is about changing files and running commands there, hold for it as well; its default effect only when that is deny.
        /// </summary>
        public const string ExternalReadAction = "external_read";

        /// <summary>Fresh per-workbook approval of the actual vision endpoint; never covered by auto-approve or Always.</summary>
        public const string WorkbookVisionAction = "workbook_vision";

        /// <summary>The same for the picture of a window that goes to another server than the conversation.</summary>
        public const string ScreenVisionAction = "screen_vision";

        static readonly ConcurrentDictionary<string, Regex> CommandPatterns = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The actions whose default effect can be changed, in display order.</summary>
        public static IReadOnlyList<string> ConfigurableActions { get; } =
            new[] { "read", "edit", "command", "mcp", "external_directory", ExternalReadAction, "build", "test", "web", ScreenAction, ScreenActAction };

        /// <summary>The default effect of each action when nothing changes it.</summary>
        public static IReadOnlyDictionary<string, PermissionEffect> BuiltInDefaults { get; } =
            new Dictionary<string, PermissionEffect>(StringComparer.OrdinalIgnoreCase)
            {
                ["read"] = PermissionEffect.Allow,
                ["edit"] = PermissionEffect.Ask,
                ["command"] = PermissionEffect.Ask,
                ["mcp"] = PermissionEffect.Ask,
                ["external_directory"] = PermissionEffect.Ask,
                [ExternalReadAction] = PermissionEffect.Allow,
                ["build"] = PermissionEffect.Ask,
                ["test"] = PermissionEffect.Ask,
                ["web"] = PermissionEffect.Ask,
                [ScreenAction] = PermissionEffect.Ask,
                [ScreenActAction] = PermissionEffect.Ask,
            };

        /// <summary>Where programs keep passwords, keys and sign-ins of the user: outside the opened folder these are not just other projects.</summary>
        const string PrivateFolders = "**/{.ssh,.gnupg,.aws,.azure,.kube,.docker,.config,.claude,.codex,.gemini,.nexacoder}";
        const string PrivateData = "**/AppData/{Roaming,Local/Google,Local/Microsoft,Local/BraveSoftware,Local/Packages}";

        /// <summary>Kept whatever the defaults say, unless a default is already stricter: secrets are asked about, .git is never edited.</summary>
        static readonly PermissionRule[] Protections =
        {
            new("read", "**/.env", PermissionEffect.Ask),
            new("read", "**/.env.*", PermissionEffect.Ask),
            new("read", "**/*.{pfx,p12,key,pem}", PermissionEffect.Ask),
            new(ExternalReadAction, PrivateFolders, PermissionEffect.Ask),
            new(ExternalReadAction, PrivateFolders + "/**", PermissionEffect.Ask),
            new(ExternalReadAction, PrivateData, PermissionEffect.Ask),
            new(ExternalReadAction, PrivateData + "/**", PermissionEffect.Ask),
            new(ExternalReadAction, "**/{nexacoder.json,nexacoder.yaml,nexacoder.yml,.git-credentials,.netrc,_netrc,.npmrc,.pypirc}", PermissionEffect.Ask), // nexacoder.*: the API key
            new(ExternalReadAction, "**/{id_rsa,id_dsa,id_ecdsa,id_ed25519,*.ppk,*.kdbx,*.publishsettings}", PermissionEffect.Ask),
            new("edit", "**/.git/**", PermissionEffect.Deny),
            new("edit", "**/.git", PermissionEffect.Deny),
            new("edit", "**/.nexacoder/**", PermissionEffect.Deny),
            new("edit", "**/.nexacoder", PermissionEffect.Deny),
        };

        readonly CompanyPolicy _policy = CompanyPolicy.Current;
        readonly List<PermissionRule> _customRules;
        bool _autoApprove;
        readonly Dictionary<string, PermissionEffect> _defaults = new(StringComparer.OrdinalIgnoreCase);
        List<PermissionRule> _rules;
        readonly List<Approval> _sessionApprovals = new();
        readonly IApprovalPrompt? _prompt;
        readonly Queue<PermissionAudit> _audit = new();
        const int MaxAuditEntries = 2048;

        /// <summary>Read-only snapshot; no raw arguments or content are stored in this audit trail.</summary>
        public IReadOnlyList<PermissionAudit> Audit
        {
            get { lock (_audit) return _audit.ToArray(); }
        }

        public void RecordExecution(PermissionRequest request, int? exitCode = null, bool timedOut = false)
            => AddAudit(request, "execution", timedOut ? "timeout" : exitCode.HasValue ? "exit-" + exitCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "blocked-or-interrupted");

        public void RecordFileWrite(string resource, bool written) =>
            AddAudit(new PermissionRequest("edit", resource, "", null), "execution", written ? "written" : "blocked-conflict");

        void AddAudit(PermissionRequest request, string kind, string outcome)
        {
            var action = ConfigurableActions.Contains(request.Action, StringComparer.OrdinalIgnoreCase) ? request.Action.ToLowerInvariant()
                : request.Action.Equals(McpStartAction, StringComparison.OrdinalIgnoreCase) ? McpStartAction :
                  request.Action.Equals(WorkbookVisionAction, StringComparison.OrdinalIgnoreCase) ? WorkbookVisionAction :
                  request.Action.Equals(ScreenVisionAction, StringComparison.OrdinalIgnoreCase) ? ScreenVisionAction : "other";
            var hash = BackupStore.HashBytes(System.Text.Encoding.UTF8.GetBytes(request.Resource + "\0" + request.Scope));
            lock (_audit)
            {
                if (_audit.Count == MaxAuditEntries) _audit.Dequeue();
                _audit.Enqueue(new PermissionAudit(DateTime.UtcNow, action, hash, kind, outcome));
            }
        }

        /// <summary>One question at a time: subagents that run at the same time may both have one.</summary>
        readonly SemaphoreSlim _asking = new(1, 1);

        /// <param name="defaults">Overrides <see cref="BuiltInDefaults"/> per action (nexacoder.json "defaultPermissions").</param>
        public PermissionEngine(IEnumerable<PermissionRule> rules, IApprovalPrompt? prompt, bool autoApprove, IReadOnlyDictionary<string, PermissionEffect>? defaults = null)
        {
            _customRules = rules.Concat(_policy.Rules).ToList();
            foreach (var pair in BuiltInDefaults) _defaults[pair.Key] = pair.Value;
            if (defaults is not null)
            {
                foreach (var pair in defaults)
                {
                    var action = NormalizeAction(pair.Key) ?? throw new ArgumentException(UnknownActionMessage(pair.Key));
                    _defaults[action] = pair.Value;
                }
            }

            _rules = BuildRules(_defaults).Concat(_customRules).ToList();
            _prompt = prompt;
            AutoApprove = autoApprove;
        }

        /// <summary>Stays off where the company policy does not allow it.</summary>
        public bool AutoApprove
        {
            get => _autoApprove;
            set => _autoApprove = value && _policy.AllowsAutoApprove;
        }

        /// <summary>The opened folder, which relative paths start from.</summary>
        public string? Root { get; init; }

        /// <summary>The project's "Always" answers, kept on this PC. Null: they hold for this session.</summary>
        public SavedApprovals? Saved { get; init; }

        /// <summary>Raised, on any thread, when an "Always" was added or deleted here.</summary>
        public event Action? ApprovalsChanged;

        /// <summary>What "Always" allows now: the saved ones, the oldest first, then those of this session only.</summary>
        public IReadOnlyList<Approval> Approvals
        {
            get
            {
                var saved = Saved?.All ?? Array.Empty<Approval>();
                lock (_sessionApprovals) return saved.Concat(_sessionApprovals).ToList();
            }
        }

        /// <summary>Asks about these again from now on. False when the file could not be changed (<see cref="SavedApprovals.Problem"/>).</summary>
        public bool Forget(IEnumerable<Approval> approvals)
        {
            bool done = true;
            foreach (var approval in approvals.ToList())
            {
                lock (_sessionApprovals) _sessionApprovals.RemoveAll(approval.Covers);
                if (Saved?.Contains(approval) == true) done &= Saved.Remove(approval);
            }

            ApprovalsChanged?.Invoke();
            return done;
        }

        readonly AsyncLocal<string?> _asker = new();

        /// <summary>
        /// Who asks, shown in front of each question, e.g. "subagent explore"; null for the agent itself. Setting it holds for
        /// the async method that sets it and what that calls.
        /// </summary>
        public string? Asker
        {
            get => _asker.Value;
            set => _asker.Value = value;
        }

        /// <summary>
        /// Set once text from the web entered this session; it stays set, as the text stays in the conversation. Web pages can
        /// carry instructions meant for the model, so from then on commands and MCP tools ask first, even with auto-approve, a
        /// rule or an "Always": a command could send the code out.
        /// </summary>
        public bool UntrustedInput { get; set; }

        /// <summary>What it came from, for the question: the first of them, as one is enough.</summary>
        string _distrusted = "web content";

        /// <summary>Sets <see cref="UntrustedInput"/> for text that is not from the web, e.g. "another program's window".</summary>
        public void DistrustFrom(string source)
        {
            if (!UntrustedInput) _distrusted = source;
            UntrustedInput = true;
        }

        /// <summary>The built-in rules with the built-in defaults.</summary>
        public static IReadOnlyList<PermissionRule> Defaults { get; } = BuildRules(BuiltInDefaults);

        /// <summary>The current default effect of each configurable action.</summary>
        public IReadOnlyDictionary<string, PermissionEffect> DefaultEffects => _defaults;

        /// <summary>The rules from nexacoder.json and the company policy, applied after the defaults.</summary>
        public IReadOnlyList<PermissionRule> CustomRules => _customRules;

        /// <summary>Changes the default effect of an action from now on (e.g. /permissions command allow).</summary>
        public void SetDefault(string action, PermissionEffect effect)
        {
            var name = NormalizeAction(action) ?? throw new ArgumentException(UnknownActionMessage(action));
            _defaults[name] = effect;
            _rules = BuildRules(_defaults).Concat(_customRules).ToList();
        }

        /// <summary>The action's canonical name, or null when its default cannot be configured.</summary>
        public static string? NormalizeAction(string? action) =>
            ConfigurableActions.FirstOrDefault(a => a.Equals(action?.Trim(), StringComparison.OrdinalIgnoreCase));

        public static string UnknownActionMessage(string action) =>
            $"Unknown permission action '{action}'. Use one of: {string.Join(", ", ConfigurableActions)}.";

        static List<PermissionRule> BuildRules(IReadOnlyDictionary<string, PermissionEffect> defaults)
        {
            var rules = new List<PermissionRule> { new("*", "**", PermissionEffect.Ask) };
            foreach (var action in ConfigurableActions) rules.Add(new PermissionRule(action, "**", defaults[action]));

            // Allow < Ask < Deny: a protection is added only where the default is looser than it.
            rules.AddRange(Protections.Where(p => p.Effect > defaults[p.Action]));
            return rules;
        }

        static bool Matches(PermissionRule rule, string action, string resource) =>
            (Glob.IsMatch(rule.Action, action) || (action.Equals(ExternalReadAction, StringComparison.OrdinalIgnoreCase) && Glob.IsMatch(rule.Action, "external_directory"))) &&
            (action.Equals(CommandAction, StringComparison.OrdinalIgnoreCase) ? CommandMatches(rule.Path, resource) : Glob.IsMatch(rule.Path, resource));

        /// <summary>
        /// A file outside the opened folder that a search leaves out, also in a folder that may be read: a rule denies it, or the
        /// user keeps passwords or keys there.
        /// </summary>
        public bool IsPrivate(string resource) =>
            Evaluate(ExternalReadAction, resource) == PermissionEffect.Deny || Protections.Any(p => p.Action == ExternalReadAction && Matches(p, ExternalReadAction, resource));

        public PermissionEffect Evaluate(string action, string resource)
        {
            var effect = PermissionEffect.Ask;
            if (_policy.RefuseFile(action, resource, Root) is not null) return PermissionEffect.Deny;
            if (_defaults.TryGetValue(action, out var initial) && initial == PermissionEffect.Deny) return PermissionEffect.Deny;
            foreach (var rule in _rules.Where(r => !r.RestrictsOnly && Matches(r, action, resource)))
            {
                if (rule.Effect == PermissionEffect.Deny) return PermissionEffect.Deny;
                effect = rule.Effect;
            }
            foreach (var rule in _customRules.Where(r => r.RestrictsOnly && Matches(r, action, resource)))
                if (rule.Effect > effect) effect = rule.Effect;
            if (Protections.Any(p => p.Effect == PermissionEffect.Deny && Matches(p, action, resource)))
                return PermissionEffect.Deny;
            if (RequiresExplicitApproval(action, resource) && effect == PermissionEffect.Allow)
                return PermissionEffect.Ask;
            return effect;
        }

        /// <summary>How many requests were not allowed so far, by a rule or by the user.</summary>
        public int Refusals => Volatile.Read(ref _refusals);

        int _refusals;

        /// <summary>These actions require a fresh, specific approval instead of a global auto-approve or cached Always.</summary>
        public bool RequiresExplicitApproval(string action, string resource) =>
            action.Equals(WorkbookVisionAction, StringComparison.OrdinalIgnoreCase) || action.Equals(ScreenVisionAction, StringComparison.OrdinalIgnoreCase) ||
            _customRules.Any(r => r.RestrictsOnly && r.Effect == PermissionEffect.Ask && Matches(r, action, resource))
            || Protections.Any(p => p.Effect == PermissionEffect.Ask && Matches(p, action, resource))
            || (action.Equals("edit", StringComparison.OrdinalIgnoreCase) && Protections.Any(p => p.Action == "read" && Matches(p, "read", resource)))
            || (action.Equals(CommandAction, StringComparison.OrdinalIgnoreCase) && HasShellOperators(resource))
            || (UntrustedInput && IsOutbound(action, resource));

        /// <summary>True for an actual noninteractive grant. Raw commands, external folders and MCP require an explicit rule or prompt.</summary>
        public bool CanProceedWithoutPrompt(string action, string resource)
        {
            var effect = Evaluate(action, resource);
            if (effect == PermissionEffect.Deny || RequiresExplicitApproval(action, resource)) return false;
            return effect == PermissionEffect.Allow || (AutoApprove &&
                (action.Equals("read", StringComparison.OrdinalIgnoreCase) || action.Equals("edit", StringComparison.OrdinalIgnoreCase)
                 || action.Equals("build", StringComparison.OrdinalIgnoreCase) || action.Equals("test", StringComparison.OrdinalIgnoreCase)));
        }

        public async Task<PermissionResult> RequestAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            try
            {
                var result = await RequestCoreAsync(request, cancellationToken);
                if (!result.Allowed) Interlocked.Increment(ref _refusals);
                AddAudit(request, "authorization", result.Allowed ? "allowed" : "denied");
                return result;
            }
            catch (OperationCanceledException)
            {
                AddAudit(request, "authorization", "cancelled");
                throw;
            }
        }

        async Task<PermissionResult> RequestCoreAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            var effect = Evaluate(request.Action, request.Resource);
            if (effect == PermissionEffect.Deny) return PermissionResult.Refused(WhyDenied(request.Action, request.Resource));
            var approval = Approval.For(request, Saved?.Root);
            bool explicitApproval = request.EveryTime || RequiresExplicitApproval(request.Action, request.Resource);
            if (UntrustedInput && IsOutbound(request.Action, request.Resource))
            {
                request = request with { Title = $"After reading {_distrusted}: " + request.Title };
                if (_prompt is null) return PermissionResult.Refused($"{request.Action} of {request.Resource} needs approval because this request read {_distrusted}, but nobody can be asked.");
            }
            else if (!explicitApproval && (CanProceedWithoutPrompt(request.Action, request.Resource) || IsAlwaysAllowed(approval)))
            {
                return PermissionResult.Granted;
            }

            if (_prompt is null) return PermissionResult.Refused($"{request.Action} of {request.Resource} needs approval, but nobody can be asked (use a permission rule or autoApprove).");

            if (Asker is { } asker) request = request with { Title = $"[{asker}] {request.Title}" };
            ApprovalDecision decision;
            await _asking.WaitAsync(cancellationToken);
            try
            {
                // "Always" may have been the answer to the question before this one.
                if (Evaluate(request.Action, request.Resource) == PermissionEffect.Deny) return PermissionResult.Refused("Blocked by a permission rule.");
                if (IsAlwaysAllowed(approval) && !request.EveryTime && !RequiresExplicitApproval(request.Action, request.Resource)) return PermissionResult.Granted;
                var remember = request.EveryTime || RequiresExplicitApproval(request.Action, request.Resource) ? RememberApproval.Never
                    : Saved is null || request.Passing || approval.MayHoldSecret ? RememberApproval.Session : RememberApproval.Project;
                decision = await _prompt.AskAsync(request with { Remember = remember }, cancellationToken);
                if (decision.Answer == ApprovalAnswer.Always && !request.EveryTime && !RequiresExplicitApproval(request.Action, request.Resource)) Remember(approval, remember == RememberApproval.Project);
            }
            finally
            {
                _asking.Release();
            }

            if (Evaluate(request.Action, request.Resource) == PermissionEffect.Deny) return PermissionResult.Refused("Blocked by a permission rule.");
            switch (decision.Answer)
            {
                case ApprovalAnswer.Always:
                    return PermissionResult.Granted;
                case ApprovalAnswer.Yes:
                    return PermissionResult.Granted;
                default:
                    var reason = $"The user denied {request.Action} of {request.Resource}.";
                    if (decision.Feedback is { } feedback && feedback.Trim().Length > 0) reason += " User feedback: " + feedback.Trim();
                    return PermissionResult.Refused(reason);
            }
        }

        /// <summary>For a resource that <see cref="Evaluate"/> denies. The policy is named: no setting of the user's changes that answer.</summary>
        public string WhyDenied(string action, string resource) =>
            _policy.RefuseFile(action, resource, Root) ??
            (_policy.Rules.Any(r => r.Effect == PermissionEffect.Deny && Matches(r, action, resource))
                ? $"{action} of {resource} is blocked by the company policy ({_policy.Summary})."
                : $"{action} of {resource} is blocked by a permission rule.");

        bool IsAlwaysAllowed(Approval approval)
        {
            lock (_sessionApprovals)
            {
                if (_sessionApprovals.Any(approval.Covers)) return true;
            }

            return Saved?.Contains(approval) == true;
        }

        /// <summary>
        /// Keeps the "always" answer to where a subagent's work is done (<see cref="Agent.Subagents.WorkPlaces"/>) with the others, so
        /// it is shown and deleted in the same place. It allows nothing.
        /// </summary>
        internal void RememberWorkPlace(string place)
        {
            var old = Approvals.Where(a => a.Action == Approval.WorkPlaceAction).ToList();
            if (old.Count > 0) Forget(old);
            Remember(new Approval(Approval.WorkPlaceAction, place, ""), Saved is not null);
        }

        void Remember(Approval approval, bool save)
        {
            // What cannot be saved still holds until the session ends.
            if (!save || !Saved!.Add(approval))
            {
                lock (_sessionApprovals)
                {
                    if (!_sessionApprovals.Any(approval.Covers)) _sessionApprovals.Add(approval);
                }
            }

            ApprovalsChanged?.Invoke();
        }

        /// <summary>
        /// Actions that can send data out of the PC: asked about again after web content was read. Opening \\server\share is one, as
        /// Windows signs in to that server.
        /// </summary>
        static bool IsOutbound(string action, string resource) =>
            action.Equals(CommandAction, StringComparison.OrdinalIgnoreCase) || action.Equals(McpAction, StringComparison.OrdinalIgnoreCase) ||
            (action.Equals(ExternalReadAction, StringComparison.OrdinalIgnoreCase) && resource.StartsWith("//", StringComparison.Ordinal));

        /// <summary>Matches a command line against a pattern in which "*" stands for any text.</summary>
        public static bool CommandMatches(string pattern, string command)
        {
            var regex = CommandPatterns.GetOrAdd(pattern.Trim(), p => new Regex(
                "^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline));
            return regex.IsMatch(command.Trim());
        }

        /// <summary>True when a cmd.exe or sh command line chains, pipes or redirects outside quotes.</summary>
        public static bool HasShellOperators(string command)
        {
            bool quoted = false;
            foreach (var c in command)
            {
                if (c == '"') quoted = !quoted;
                else if (!quoted && (c is '&' or '|' or '<' or '>' or '^' or ';' or '`' or '\n' or '\r')) return true;
                else if (c == '%' || c == '$') return true;
            }

            return false;
        }
    }
}
