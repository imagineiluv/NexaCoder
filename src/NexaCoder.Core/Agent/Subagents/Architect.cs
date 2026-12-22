using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <summary>
    /// Splits a change in two (agent.architect), as aider's architect mode: first a stronger model, or the same one thinking, looks
    /// at the code and writes down what to change; then the main model carries it out with the instructions before it.
    /// </summary>
    public sealed class Architect
    {
        const string NoChange = "NO CHANGE";

        readonly SubagentRunner _runner;
        readonly ToolContext _context;

        public Architect(SubagentRunner runner, ToolContext context)
        {
            _runner = runner;
            _context = context;
        }

        /// <summary>agent.architect: "off", "escalation" (the model of llm.escalation) or "same"; null when it is none of them.</summary>
        public static string? Mode(NexaConfig config) => (config.Agent.Architect ?? "").Trim().ToLowerInvariant() switch
        {
            "" or "off" => "off",
            "escalation" => "escalation",
            "same" => "same",
            _ => null,
        };

        /// <summary>Whether a request is a change worth designing. A rename is not: rename_symbol does it in one call.</summary>
        internal static bool Fits(string request) =>
            RuleClassifier.Classify(request) is { Found: true } route && route.Groups.Contains(ToolGroups.Edit) && Recipes.KindOf(request) != "rename";

        /// <summary>The instructions, as a note for the main model; null when there are none, and it works as without an architect.</summary>
        /// <param name="located">Where the names in the request are, when that was looked up.</param>
        public async Task<string?> PlanAsync(string request, string? located, IAgentObserver observer, CancellationToken cancellationToken)
        {
            observer.OnNotice("The architect looks at the code first (agent.architect).");
            var (result, finished) = await _runner.RunAsync(SubagentKind.Architect, located is null ? request : located + "\n\n" + request, null, _context, observer, cancellationToken);
            if (!finished || result.IsError)
            {
                observer.OnNotice("The architect did not finish; going on without its instructions.");
                return null;
            }

            // Its first line says how many steps it took.
            var plan = result.Output.Substring(result.Output.IndexOf('\n') + 1).Trim();
            if (plan.TrimStart('*', '#', ' ').StartsWith(NoChange, StringComparison.OrdinalIgnoreCase)) return null;
            return "Another model looked at the code and wrote these instructions for the request that follows. Carry them out step by step: read each place before you " +
                   "edit it, and when the code is not as they say, trust the code. Then build and check as usual.\n\n" + plan;
        }

        internal const string Rules = @"# Your part
You design a change, and another model carries it out. It is weaker than you, has not seen the code, and knows only what your last reply says. You change nothing yourself.

# Your last reply
Instructions of at most 800 words, in the language of the request:
1. The cause or the design, in one to three sentences.
2. The steps in order. For each: the file, the type and member with its line numbers, and exactly what to change. Write out the new code when it is not obvious, only the members or lines that change, and never leave code out with a comment.
3. The other places that have to change with it, each as path:line: callers, implementations, tests, project files.
4. How to check the result: which tests to run or add.
Do not describe how you searched. When the request needs no change to a file, reply with " + NoChange + @" alone.";
    }
}
