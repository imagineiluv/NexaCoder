using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    /// <summary>A rule matches an action (read, edit, external_directory) and a resource path, both as globs.</summary>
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
    /// of the session but never override a deny rule.
    /// </summary>
    public sealed class PermissionEngine
    {
        readonly List<PermissionRule> _rules;
        readonly HashSet<string> _alwaysAllowed = new(StringComparer.OrdinalIgnoreCase);
        readonly IApprovalPrompt? _prompt;

        public PermissionEngine(IEnumerable<PermissionRule> rules, IApprovalPrompt? prompt, bool autoApprove)
        {
            _rules = Defaults.Concat(rules).ToList();
            _prompt = prompt;
            AutoApprove = autoApprove;
        }

        public bool AutoApprove { get; set; }

        public static IReadOnlyList<PermissionRule> Defaults { get; } =
        new PermissionRule[] {        new("*", "**", PermissionEffect.Ask),
            new("read", "**", PermissionEffect.Allow),
            new("read", "**/.env", PermissionEffect.Ask),
            new("read", "**/.env.*", PermissionEffect.Ask),
            new("read", "**/*.{pfx,p12,key,pem}", PermissionEffect.Ask),
            new("edit", "**", PermissionEffect.Ask),
            new("edit", "**/.git/**", PermissionEffect.Deny),
            new("external_directory", "**", PermissionEffect.Ask),
        };

        public PermissionEffect Evaluate(string action, string resource)
        {
            var effect = PermissionEffect.Ask;
            foreach (var rule in _rules)
            {
                if (Glob.IsMatch(rule.Action, action) && Glob.IsMatch(rule.Path, resource)) effect = rule.Effect;
            }

            return effect;
        }

        public async Task<PermissionResult> RequestAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            var effect = Evaluate(request.Action, request.Resource);
            if (effect == PermissionEffect.Deny) return PermissionResult.Refused($"{request.Action} of {request.Resource} is blocked by a permission rule.");
            if (effect == PermissionEffect.Allow || AutoApprove || _alwaysAllowed.Contains(request.Action)) return PermissionResult.Granted;
            if (_prompt is null) return PermissionResult.Refused($"{request.Action} of {request.Resource} needs approval, but nobody can be asked (use a permission rule or autoApprove).");

            var decision = await _prompt.AskAsync(request, cancellationToken);
            switch (decision.Answer)
            {
                case ApprovalAnswer.Always:
                    _alwaysAllowed.Add(request.Action);
                    return PermissionResult.Granted;
                case ApprovalAnswer.Yes:
                    return PermissionResult.Granted;
                default:
                    var reason = $"The user denied {request.Action} of {request.Resource}.";
                    if (decision.Feedback is { } feedback && feedback.Trim().Length > 0) reason += " User feedback: " + feedback.Trim();
                    return PermissionResult.Refused(reason);
            }
        }
    }
}
