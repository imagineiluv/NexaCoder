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

        // DeepSeek's V4 family: "deepseek-ai/DeepSeek-V4.1-Flash-1214", "deepseek-v4-pro", and "deepseek-flash" on its own server.
        static readonly Regex DeepSeek4 = new(@"deepseek[-_ ]*(?:v?4(?!\d)|flash)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex DeepSeek41 = new(@"deepseek[-_ ]*(?:v?4[._]1(?!\d)|flash)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // GLM-5.2's published checkpoint family, including quantized variants and served aliases.
        // Match a whole model-family segment, not GLM-5.20 or a name that merely contains "glm".
        static readonly Regex Glm52 = new(@"(?:^|[/_. -])glm[-_ ]*5[._-]2(?=$|[/_. :\[\]-])(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // "zai-org/GLM-5.3-Flash", "glm-5-3-flash".
        static readonly Regex Glm53 = new(@"glm[-_ ]*5[._-]?3(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // "meta-models/Muse-Glimmer-1.5-30B", "Muse-Glimmer-30B-6bit".
        static readonly Regex MuseGlimmer = new(@"muse[-_ ]*glimmer", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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

            // DeepSeek-V4.1-Flash-1214's model card: 1.0 / 1.0 ("deepseek-flash" is the name of its newest version on DeepSeek's
            // server). The first V4.1-Flash was measured as an agent with 1.0 / 0.95. V4: 1.0 / 1.0 (vLLM's recipe).
            (Name(@"deepseek[\w.\- ]*1214|deepseek[-_ ]*flash"), new Preset("DeepSeek-V4.1-Flash-1214", 1.0, 1.0, null, null, Thinks: true)),
            (DeepSeek41, new Preset("DeepSeek-V4.1", 1.0, 0.95, null, null, Thinks: true)),
            (DeepSeek4, new Preset("DeepSeek-V4", 1.0, 1.0, null, null, Thinks: true)),

            // GLM-5.2's generation_config.json (not GLM-5.3's reasoning protocol).
            (Glm52, new Preset("GLM-5.2", 1.0, 0.95, null, null, Thinks: true)),

            // GLM-5.3-Flash's generation_config.json and Z.ai's guide.
            (Name(@"glm[-_ ]*5[._-]?3[-_ ]*flash"), new Preset("GLM-5.3-Flash", 1.0, 0.95, null, null, Thinks: true)),

            // Meta's Muse Glimmer 1.0 and 1.5: model cards and generation_config.json. "Do not run greedy."
            (MuseGlimmer, new Preset("Muse Glimmer", 1.0, 0.95, 64, null, Thinks: true)),

            // Llama 3.1, 3.3 and 4: generation_config.json.
            (Name(@"llama[-_ ]*[34](?!\d)"), new Preset("Llama", 0.6, 0.9, null, null)),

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

        /// <summary>DeepSeek V4 or V4.1: with tools, it wants the reasoning of every earlier reply back. Not R1 or V3, which refuse it.</summary>
        public static bool IsDeepSeek4(string? model) => model is not null && DeepSeek4.IsMatch(model);

        /// <summary>GLM-5.2 accepts high and max effort in its published template; its default is max.</summary>
        public static bool IsGlm52(string? model) => model is not null && Glm52.IsMatch(model);

        /// <summary>
        /// GLM-5.3, which always thinks: its chat template has reasoning_effort and clear_thinking, and no enable_thinking. SGLang
        /// lets a request with tools and enable_thinking false run on to its output limit (sgl-project/sglang issue 48336).
        /// </summary>
        public static bool IsGlm53(string? model) => model is not null && Glm53.IsMatch(model);

        /// <summary>
        /// Meta's Muse Glimmer, which always thinks. The chat template of 1.5 has reasoning_effort (low, medium, high or xhigh, and an
        /// error for anything else), that of 1.0 has reasoning_strength.
        /// </summary>
        public static bool IsMuseGlimmer(string? model) => model is not null && MuseGlimmer.IsMatch(model);

        /// <summary>DeepSeek V4.1, whose thinking effort is a number from 1 to 100.</summary>
        public static bool IsDeepSeek41(string? model) => model is not null && DeepSeek41.IsMatch(model);
    }
}
