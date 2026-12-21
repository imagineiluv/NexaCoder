using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Llm
{
    /// <summary>The sampling values sent with a request; null ones are left out. <see cref="Family"/> names the model's recommended values in use.</summary>
    public sealed record Sampling(double? Temperature, double? TopP, int? TopK, double? RepetitionPenalty, string? Family)
    {
        /// <summary>"temperature 0.7, top_p 0.8, top_k 20, repetition_penalty 1.05", or "server defaults".</summary>
        public string Describe()
        {
            var parts = new List<string>();
            if (Temperature is double t) parts.Add("temperature " + t.ToString(CultureInfo.InvariantCulture));
            if (TopP is double p) parts.Add("top_p " + p.ToString(CultureInfo.InvariantCulture));
            if (TopK is int k) parts.Add("top_k " + k.ToString(CultureInfo.InvariantCulture));
            if (RepetitionPenalty is double r) parts.Add("repetition_penalty " + r.ToString(CultureInfo.InvariantCulture));
            return parts.Count == 0 ? "server defaults" : string.Join(", ", parts);
        }
    }

    /// <summary>
    /// The sampling values the model makers recommend, by model name. Small models do worse with other values: Qwen3 repeats
    /// itself without end under greedy (very low temperature) decoding, and gpt-oss is tuned for temperature 1.
    /// Values set in the settings always win.
    /// </summary>
    public static class SamplingPresets
    {
        /// <param name="Thinks">The model reasons before it answers, which counts toward the output limit.</param>
        public sealed record Preset(string Family, double? Temperature, double? TopP, int? TopK, double? RepetitionPenalty, bool Thinks = false);

        static readonly Regex GptOss = new(@"gpt[-_ ]?oss", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // First match wins, so the more specific names come first.
        static readonly (Regex Name, Preset Preset)[] Presets =
        {
            // Qwen3-Coder and Qwen2.5-Coder model cards and generation_config.json.
            (Name(@"qwen[-_ ]?3[\w.-]*coder|qwen3coder"), new Preset("Qwen3-Coder", 0.7, 0.8, 20, 1.05)),
            (Name(@"qwen[-_ ]?2\.5[\w.-]*coder"), new Preset("Qwen2.5-Coder", 0.7, 0.8, 20, 1.05)),

            // Qwen3: instruct (non-thinking) models 0.7 / 0.8 / 20, thinking models 0.6 / 0.95 / 20. "Do not use greedy decoding."
            (Name(@"qwen[-_ ]?3[\w.-]*instruct"), new Preset("Qwen3 instruct", 0.7, 0.8, 20, null)),
            (Name(@"qwen[-_ ]?3|qwq"), new Preset("Qwen3 thinking", 0.6, 0.95, 20, null, Thinks: true)),

            // OpenAI's gpt-oss: temperature 1.0, top_p 1.0.
            (GptOss, new Preset("gpt-oss", 1.0, 1.0, null, null, Thinks: true)),

            // Mistral's Devstral model card: temperature 0.15.
            (Name(@"devstral"), new Preset("Devstral", 0.15, null, null, null)),

            // Gemma: temperature 1.0, top_k 64, top_p 0.95.
            (Name(@"gemma"), new Preset("Gemma", 1.0, 0.95, 64, null)),

            // Gemini 3 and later: Google recommends the default (1.0); lower values can make it loop.
            (Name(@"gemini"), new Preset("Gemini", null, null, null, null, Thinks: true)),
        };

        static Regex Name(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The recommended values for <paramref name="model"/>, or null for a model not in the list.</summary>
        public static Preset? For(string? model)
        {
            if (string.IsNullOrWhiteSpace(model)) return null;
            foreach (var (name, preset) in Presets)
            {
                if (name.IsMatch(model)) return preset;
            }

            return null;
        }

        public static bool IsGptOss(string? model) => model is not null && GptOss.IsMatch(model);
    }
}
