using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
    }

    public sealed record PermissionRequest(string Action, string Resource, string Title, string? Preview);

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
    /// Evaluates rules in order (last match wins, default ask). "Always" answers allow the action for the rest
    /// of the session (for commands: that exact command line) but never override a deny rule.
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

        static readonly ConcurrentDictionary<string, Regex> CommandPatterns = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The actions whose default effect can be changed, in display order.</summary>
        public static IReadOnlyList<string> ConfigurableActions { get; } =
            new[] { "read", "edit", "command", "mcp", "external_directory", "build", "test", "web" };

        /// <summary>The default effect of each action when nothing changes it.</summary>
        public static IReadOnlyDictionary<string, PermissionEffect> BuiltInDefaults { get; } =
            new Dictionary<string, PermissionEffect>(StringComparer.OrdinalIgnoreCase)
            {
                ["read"] = PermissionEffect.Allow,
                ["edit"] = PermissionEffect.Ask,
                ["command"] = PermissionEffect.Ask,
                ["mcp"] = PermissionEffect.Ask,
                ["external_directory"] = PermissionEffect.Ask,
                ["build"] = PermissionEffect.Allow,
                ["test"] = PermissionEffect.Allow,
                ["web"] = PermissionEffect.Ask,
            };

        /// <summary>Kept whatever the defaults say, unless a default is already stricter: secrets are asked about, .git is never edited.</summary>
        static readonly PermissionRule[] Protections =
        {
            new("read", "**/.env", PermissionEffect.Ask),
            new("read", "**/.env.*", PermissionEffect.Ask),
            new("read", "**/*.{pfx,p12,key,pem}", PermissionEffect.Ask),
            new("edit", "**/.git/**", PermissionEffect.Deny),
        };

        readonly List<PermissionRule> _customRules;
        readonly Dictionary<string, PermissionEffect> _defaults = new(StringComparer.OrdinalIgnoreCase);
        List<PermissionRule> _rules;
        readonly HashSet<string> _alwaysAllowed = new(StringComparer.OrdinalIgnoreCase);
        readonly IApprovalPrompt? _prompt;

        /// <summary>One question at a time: subagents that run at the same time may both have one.</summary>
        readonly SemaphoreSlim _asking = new(1, 1);

        /// <param name="defaults">Overrides <see cref="BuiltInDefaults"/> per action (nexacoder.json "defaultPermissions").</param>
        public PermissionEngine(IEnumerable<PermissionRule> rules, IApprovalPrompt? prompt, bool autoApprove, IReadOnlyDictionary<string, PermissionEffect>? defaults = null)
        {
            _customRules = rules.ToList();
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

        public bool AutoApprove { get; set; }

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

        /// <summary>The built-in rules with the built-in defaults.</summary>
        public static IReadOnlyList<PermissionRule> Defaults { get; } = BuildRules(BuiltInDefaults);

        /// <summary>The current default effect of each configurable action.</summary>
        public IReadOnlyDictionary<string, PermissionEffect> DefaultEffects => _defaults;

        /// <summary>The rules from nexacoder.json, applied after the defaults.</summary>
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

        public PermissionEffect Evaluate(string action, string resource)
        {
            bool isCommand = action.Equals(CommandAction, StringComparison.OrdinalIgnoreCase);
            var effect = PermissionEffect.Ask;
            foreach (var rule in _rules)
            {
                if (!Glob.IsMatch(rule.Action, action)) continue;
                if (isCommand ? CommandMatches(rule.Path, resource) : Glob.IsMatch(rule.Path, resource)) effect = rule.Effect;
            }

            // An allow rule such as "git *" must not also allow "git status & del ...": chained or redirected
            // commands are asked about unless a rule denies them.
            if (isCommand && effect == PermissionEffect.Allow && HasShellOperators(resource)) effect = PermissionEffect.Ask;
            return effect;
        }

        /// <summary>How many requests were not allowed so far, by a rule or by the user.</summary>
        public int Refusals => Volatile.Read(ref _refusals);

        int _refusals;

        public async Task<PermissionResult> RequestAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            var result = await DecideAsync(request, cancellationToken);
            if (!result.Allowed) Interlocked.Increment(ref _refusals);
            return result;
        }

        async Task<PermissionResult> DecideAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            var effect = Evaluate(request.Action, request.Resource);
            if (effect == PermissionEffect.Deny) return PermissionResult.Refused($"{request.Action} of {request.Resource} is blocked by a permission rule.");
            var alwaysKey = AlwaysKey(request);
            bool web = request.Action.Equals(WebAction, StringComparison.OrdinalIgnoreCase);
            if (UntrustedInput && IsOutbound(request.Action))
            {
                request = request with { Title = "After reading web content: " + request.Title };
                if (_prompt is null) return PermissionResult.Refused($"{request.Action} of {request.Resource} needs approval because this request read web content, but nobody can be asked.");
            }
            else if (effect == PermissionEffect.Allow || (AutoApprove && !web) || IsAlwaysAllowed(alwaysKey))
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
                if (IsAlwaysAllowed(alwaysKey) && !(UntrustedInput && IsOutbound(request.Action))) return PermissionResult.Granted;
                decision = await _prompt.AskAsync(request, cancellationToken);
                if (decision.Answer == ApprovalAnswer.Always)
                {
                    lock (_alwaysAllowed) _alwaysAllowed.Add(alwaysKey);
                }
            }
            finally
            {
                _asking.Release();
            }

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

        bool IsAlwaysAllowed(string key)
        {
            lock (_alwaysAllowed) return _alwaysAllowed.Contains(key);
        }

        /// <summary>"Always" covers an action, except for commands, MCP tools and the web, where it covers that command line, tool or host.</summary>
        static string AlwaysKey(PermissionRequest request) =>
            request.Action.Equals(CommandAction, StringComparison.OrdinalIgnoreCase) || request.Action.Equals(McpAction, StringComparison.OrdinalIgnoreCase) ||
            request.Action.Equals(WebAction, StringComparison.OrdinalIgnoreCase)
                ? request.Action.ToLowerInvariant() + "\u0000" + request.Resource.Trim()
                : request.Action;

        /// <summary>Actions that can send data out of the PC: asked about again after web content was read.</summary>
        static bool IsOutbound(string action) =>
            action.Equals(CommandAction, StringComparison.OrdinalIgnoreCase) || action.Equals(McpAction, StringComparison.OrdinalIgnoreCase);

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
