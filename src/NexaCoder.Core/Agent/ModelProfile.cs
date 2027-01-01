using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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

        // Keep full instructions and tools; add bounded client evidence for gpt-oss-20b without assuming server capabilities.
        public static readonly ModelProfile GptOss = new("gpt-oss", false, Array.Empty<string>(), 0.65, 1200);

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

        public bool GuidedHints => this == Small || this == GptOss;

        // GLM 5.2 and Muse Glimmer retain their complete tool definitions and instructions, but benefit
        // from bounded compiler evidence and corrective next-step hints. Muse often runs with only 8K
        // context, so keep its request map especially short.
        public static bool GuidedEvidence(NexaConfig config) => For(config).GuidedHints || NamedFileEvidence(config);
        internal static bool NamedFileEvidence(NexaConfig config) =>
            NexaCoder.Core.Llm.SamplingPresets.IsGlm52(config.Llm.Model) || NexaCoder.Core.Llm.SamplingPresets.IsMuseGlimmer(config.Llm.Model);
        public static int EffectiveRequestMapChars(NexaConfig config) => config.Agent.RequestMapChars ??
            Math.Max(For(config).RequestMapChars, NexaCoder.Core.Llm.SamplingPresets.IsGlm52(config.Llm.Model) ? 1200 :
                NexaCoder.Core.Llm.SamplingPresets.IsMuseGlimmer(config.Llm.Model) ? 800 : 0);

        /// <summary>The system prompt has the 8 most important rules and an example instead of all rules.</summary>
        public bool ShortRules { get; }

        /// <summary>The value of agent.pruneThreshold when it is not set.</summary>
        public double PruneThreshold { get; }

        /// <summary>The value of agent.requestMapChars when it is not set.</summary>
        public int RequestMapChars { get; }

        /// <summary>Tools the model is not offered.</summary>
        public IReadOnlyCollection<string> WithoutTools { get; }

        static ModelProfile? Named(string? name) => (name ?? "").Trim().ToLowerInvariant() switch
        {
            "small" => Small,
            "full" => Full,
            "gpt-oss" => GptOss,
            _ => null,
        };

        static readonly Regex Oss20 = new(@"(?:^|[/_. -])gpt[-_ ]?oss[-_ ]?20b(?:$|[/.:_ -])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Manual profile wins, then exact model ID, most specific wildcard, then conservative family defaults.</summary>
        public static ModelProfile For(NexaConfig config)
        {
            if (Named(config.Agent.Profile) is { } manual) return manual;
            var model = config.Llm.Model ?? "";
            var rules = config.Agent.ModelProfiles;
            if (rules is not null)
            {
                var selected = rules.Where(r => ValidPattern(r.Key) && Matches(r.Key, model))
                    .OrderBy(r => r.Key.Contains('*') ? 1 : 0)
                    .ThenByDescending(r => r.Key.Count(c => c != '*'))
                    .ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (Named(selected.Value) is { } custom) return custom;
            }
            if (Oss20.IsMatch(model)) return GptOss;
            return IsSmall(model) ? Small : Full;
        }

        static bool ValidPattern(string pattern) => !string.IsNullOrWhiteSpace(pattern) && pattern.Length <= 128 && pattern.Count(c => c == '*') <= 4;
        // Literal model ID matching with '*' across namespaces. No user-configured regex or backtracking timeout.
        static bool Matches(string pattern, string model)
        {
            if (!pattern.Contains('*')) return string.Equals(pattern, model, StringComparison.OrdinalIgnoreCase);
            int p = 0, m = 0, star = -1, retry = 0;
            while (m < model.Length)
            {
                if (p < pattern.Length && pattern[p] == '*') { star = p++; retry = m; }
                else if (p < pattern.Length && char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(model[m])) { p++; m++; }
                else if (star >= 0) { p = star + 1; m = ++retry; }
                else return false;
            }
            while (p < pattern.Length && pattern[p] == '*') p++;
            return p == pattern.Length;
        }

        internal static void ValidateRules(Dictionary<string, string>? rules)
        {
            if (rules is null || rules.Count > 64) throw new InvalidDataException("agent.modelProfiles must contain at most 64 model rules.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in rules)
                if (!ValidPattern(rule.Key) || !seen.Add(rule.Key) || (Named(rule.Value) is null && !string.Equals(rule.Value, "auto", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Invalid agent.modelProfiles rule. Use a model ID or wildcard and auto, small, full or gpt-oss.");
        }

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
