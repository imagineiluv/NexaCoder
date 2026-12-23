using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// How much a model is given to work with. A 7-14B model follows only the first of many rules and picks the wrong one of
    /// many tools, so the small profile has fewer of both, and one worked example.
    /// </summary>
    public sealed class ModelProfile
    {
        /// <summary>Models up to this many billion parameters get the small profile.</summary>
        const double SmallUpTo = 14;

        // "qwen3-8b", "Qwen2.5-Coder-14B-Instruct", "gemma-3n-e4b", "qwen2.5-coder:7b"; not "4bit" or the "a3b" of "30b-a3b".
        static readonly Regex Size = new(@"(?<![a-z0-9.])e?(?<billions>\d+(?:\.\d+)?)b(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static readonly ModelProfile Full = new("full", false, Array.Empty<string>(), 0.8, 0);

        /// <summary>
        /// Without outline (find_symbol and read do), remember (small models save what is not worth it), changes (the
        /// review before finishing shows the same) and compare_projects (its result comes with a request that compares two).
        /// </summary>
        public static readonly ModelProfile Small = new("small", true, new[] { "outline", "remember", "changes", "compare_projects" }, 0.5, 1500);

        ModelProfile(string name, bool shortRules, IReadOnlyCollection<string> withoutTools, double pruneThreshold, int requestMapChars)
        {
            RequestMapChars = requestMapChars;
            PruneThreshold = pruneThreshold;
            Name = name;
            ShortRules = shortRules;
            WithoutTools = withoutTools;
        }

        public string Name { get; }

        /// <summary>The system prompt has the 8 most important rules and an example instead of all rules.</summary>
        public bool ShortRules { get; }

        /// <summary>The value of agent.pruneThreshold when it is not set.</summary>
        public double PruneThreshold { get; }

        /// <summary>The value of agent.requestMapChars when it is not set.</summary>
        public int RequestMapChars { get; }

        /// <summary>Tools the model is not offered.</summary>
        public IReadOnlyCollection<string> WithoutTools { get; }

        /// <summary>The profile set as agent.profile; with "auto" the one that fits the size in the model's name.</summary>
        public static ModelProfile For(NexaConfig config) => (config.Agent.Profile ?? "").Trim().ToLowerInvariant() switch
        {
            "small" => Small,
            "full" => Full,
            _ => IsSmall(config.Llm.Model) ? Small : Full,
        };

        /// <summary>Whether the name gives a size of 14B or less. A name without a size counts as large.</summary>
        internal static bool IsSmall(string? model)
        {
            double largest = 0;
            foreach (Match m in Size.Matches(model ?? ""))
            {
                largest = Math.Max(largest, double.Parse(m.Groups["billions"].Value, CultureInfo.InvariantCulture));
            }

            return largest > 0 && largest <= SmallUpTo;
        }
    }
}
