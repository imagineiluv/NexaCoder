using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace NexaCoder.Core.Llm
{
    /// <summary>Connection settings for an OpenAI-compatible /v1/chat/completions server.</summary>
    public sealed class LlmOptions
    {
        /// <summary>Base URL including /v1, e.g. http://127.0.0.1:8080/v1 (llama.cpp) or http://127.0.0.1:11434/v1 (Ollama).</summary>
        public string BaseUrl { get; set; } = "http://127.0.0.1:8080/v1";

        public string? ApiKey { get; set; }

        public string Model { get; set; } = "local";

        /// <summary>The context size the server actually runs with (llama.cpp -c, Ollama OLLAMA_CONTEXT_LENGTH, vLLM --max-model-len, SGLang --context-length).</summary>
        public int ContextWindow { get; set; } = 32768;

        /// <summary><see cref="MaxOutputTokens"/> when nothing else was set.</summary>
        public const int DefaultMaxOutputTokens = 25_000;

        /// <summary>
        /// The longest reply, thinking included; as much of it is asked for as the context window has room for beside the prompt.
        /// Not set: 25,000.
        /// </summary>
        public int MaxOutputTokens
        {
            get => _maxOutputTokens ?? DefaultMaxOutputTokens;
            set => _maxOutputTokens = value;
        }

        /// <summary>
        /// What the conversation leaves free for the reply in any case, so that a long <see cref="MaxOutputTokens"/> does not push the
        /// request and the files read out of a small context window: a quarter of the window, in one of 32768 or less 4096, or 8192
        /// for a model known to think before it answers when the window has room for it. A reply is longer when the prompt is short.
        /// </summary>
        [JsonIgnore]
        public int ReservedOutputTokens => Math.Min(MaxOutputTokens,
            ContextWindow > 32768 ? ContextWindow / 4 : ContextWindow == 32768 && SamplingPresets.For(Model) is { Thinks: true } ? 8192 : 4096);

        int? _maxOutputTokens;

        /// <summary><see cref="MaxOutputTokens"/> as it was set; null: not set, so it is the default.</summary>
        [JsonIgnore]
        public int? GivenMaxOutputTokens
        {
            get => _maxOutputTokens;
            set => _maxOutputTokens = value;
        }

        /// <summary>
        /// Sampling temperature. Not set: the value recommended for the model (<see cref="SamplingPresets"/>), else 0.2.
        /// null: not sent (the server's default).
        /// </summary>
        public double? Temperature
        {
            get => _temperature;
            set
            {
                _temperature = value;
                _temperatureSet = true;
            }
        }

        /// <summary>Sent as top_p. Not set: the value recommended for the model, else not sent. null: not sent.</summary>
        public double? TopP
        {
            get => _topP;
            set
            {
                _topP = value;
                _topPSet = true;
            }
        }

        /// <summary>Sent as top_k (vLLM, SGLang, llama.cpp; not part of the OpenAI API). Not set: as recommended for the model.</summary>
        public int? TopK
        {
            get => _topK;
            set
            {
                _topK = value;
                _topKSet = true;
            }
        }

        /// <summary>Sent as repetition_penalty (vLLM, SGLang; llama.cpp calls it repeat_penalty, set through extraBody). Not set: as recommended for the model.</summary>
        public double? RepetitionPenalty
        {
            get => _repetitionPenalty;
            set
            {
                _repetitionPenalty = value;
                _repetitionPenaltySet = true;
            }
        }

        /// <summary>
        /// Sent as seed: the same question then gets (nearly) the same answer again. The same request sent once more within a
        /// session gets the next number, or asking again would be no use. null: not sent, so every answer is a new draw.
        /// </summary>
        public long? Seed { get; set; } = 42;

        double? _temperature = 0.2;
        double? _topP;
        int? _topK;
        double? _repetitionPenalty;
        bool _temperatureSet, _topPSet, _topKSet, _repetitionPenaltySet;

        /// <summary>
        /// The sampling values sent with each request: the ones set in the settings, and for the rest the values recommended for
        /// the model, such as Qwen3-Coder's temperature 0.7, top_p 0.8, top_k 20 and repetition_penalty 1.05.
        /// </summary>
        public Sampling EffectiveSampling()
        {
            var preset = SamplingPresets.For(Model);
            return new Sampling(
                _temperatureSet ? _temperature : preset is null ? _temperature : preset.Temperature,
                _topPSet ? _topP : preset?.TopP,
                _topKSet ? _topK : preset?.TopK,
                _repetitionPenaltySet ? _repetitionPenalty : preset?.RepetitionPenalty,
                preset is not null && !(_temperatureSet && _topPSet && _topKSet && _repetitionPenaltySet) ? preset.Family : null);
        }

        /// <summary>"native": send tools and read tool_calls. "text": describe tools in the prompt and parse &lt;tool_call&gt; blocks.</summary>
        public string ToolMode { get; set; } = "native";

        /// <summary>Ask for token usage in the stream (stream_options.include_usage).</summary>
        public bool StreamUsage { get; set; } = true;

        /// <summary>Sent as parallel_tool_calls when set (llama.cpp needs true to emit several calls per turn).</summary>
        public bool? ParallelToolCalls { get; set; }

        /// <summary>
        /// After a reply that announced a step without taking it, or a second call to a tool that does not exist, send tool_choice "required" with the next request, so the
        /// server makes the model call a tool. A server that refuses the field is asked again without it.
        /// </summary>
        public bool ForceToolOnNudge { get; set; } = true;

        /// <summary>
        /// Whether the model sees pictures: then those attached to a request are sent to it. null (default): when its name says so
        /// ("Qwen3-VL-32B"). 'nexacoder imagecheck' finds out.
        /// </summary>
        public bool? Vision { get; set; }

        /// <summary>Whether pictures are sent to the model (see <see cref="Vision"/>).</summary>
        public bool SeesImages => Vision ?? Found ?? ChatImage.NameSaysVision(Model);

        /// <summary>Whether the settings, the model's name or a test picture say what <see cref="SeesImages"/> is; otherwise it is a guess.</summary>
        public bool KnowsSight => Vision is not null || Found is not null || ChatImage.NameSaysVision(Model);

        (string Model, bool Sees)? _found;

        bool? Found => _found is { } found && found.Model == Model ? found.Sees : null;

        /// <summary>Keeps what a test picture showed about the model in use (see <see cref="PictureCheck"/>); null forgets it.</summary>
        public void FoundSight(bool? sees) => _found = sees is bool known ? (Model, known) : null;

        /// <summary>"none" (default, a local server needs no proxy), "system", or a proxy URL.</summary>
        public string Proxy { get; set; } = "none";

        /// <summary>Abort when the server sends nothing for this long (model loading can be slow); sooner when it gave signs of life until then (<see cref="SignsOfLife"/>).</summary>
        public int IdleTimeoutSeconds { get; set; } = 300;

        /// <summary>
        /// The same for a reply that has begun; 0: found out from the speed of the reply (60 s, longer where tools are offered). Only for a server that sends a reply bit by bit: some hold
        /// a tool call back until it is complete, and are silent for as long as they write it.
        /// </summary>
        public int StreamPauseSeconds { get; set; }

        /// <summary>
        /// Send the model's reasoning back with its tool calls (as reasoning and reasoning_content), for the steps of the
        /// current request; earlier requests go without it. null (default): for gpt-oss, which OpenAI says needs it between
        /// tool calls, for Muse Glimmer, whose chat template takes it, and for DeepSeek V4 and GLM-5.3 (see
        /// <see cref="SendsAllReasoning"/>). Other servers may refuse the field.
        /// GLM 5.2 defaults to no replay; explicit opt-in sends current-turn reasoning_content only.
        /// </summary>
        public bool? SendReasoning { get; set; }

        /// <summary>Whether reasoning goes back to the server (see <see cref="SendReasoning"/>).</summary>
        public bool SendsReasoning => SendReasoning ?? (SamplingPresets.IsGptOss(Model) || SamplingPresets.IsMuseGlimmer(Model) || KeepsReasoning);

        bool KeepsReasoning => SamplingPresets.IsDeepSeek4(Model) || SamplingPresets.IsGlm53(Model);

        /// <summary>
        /// The reasoning of every reply goes back, not only of the current request's. DeepSeek V4: "in all subsequent requests",
        /// or its own server answers 400; its chat template keeps all of it once tools are offered. GLM-5.3: Z.ai recommends it
        /// for coding agents ("preserved thinking").
        /// </summary>
        public bool SendsAllReasoning => SendsReasoning && KeepsReasoning;

        /// <summary>A copy, with what was set in the settings and what was left to the model's recommended values.</summary>
        public LlmOptions Clone()
        {
            var copy = (LlmOptions)MemberwiseClone();
            copy.ExtraBody = ExtraBody?.DeepClone() as JsonObject;
            return copy;
        }

        /// <summary>
        /// These settings with some changed, for a second model: "agent.subagent.llm" and the like. With another model the values
        /// that suit a model (sampling, output limit, thinking, extraBody) start over instead of being taken along, and the API
        /// key only goes along to the same server.
        /// </summary>
        public LlmOptions With(JsonObject changes)
        {
            var given = changes.Deserialize<LlmOptions>(Config.NexaConfig.JsonOptions) ?? new LlmOptions();
            bool Has(string name) => changes.Any(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
            var result = !Has(nameof(Model)) || given.Model == Model
                ? Clone()
                : new LlmOptions
                {
                    BaseUrl = BaseUrl,
                    ApiKey = ApiKey,
                    ContextWindow = ContextWindow,
                    Seed = Seed,
                    ToolMode = ToolMode,
                    StreamUsage = StreamUsage,
                    ParallelToolCalls = ParallelToolCalls,
                    ForceToolOnNudge = ForceToolOnNudge,
                    Proxy = Proxy,
                    IdleTimeoutSeconds = IdleTimeoutSeconds,
                    StreamPauseSeconds = StreamPauseSeconds,
                };
            foreach (var property in typeof(LlmOptions).GetProperties().Where(p => p.CanWrite && Has(p.Name))) property.SetValue(result, property.GetValue(given));
            if (!Has(nameof(ApiKey)) && !Config.NexaConfig.SameServer(BaseUrl, result.BaseUrl)) result.ApiKey = null;
            result.Escalation = null; // a second model has no second model
            result.VisionModel = null;
            return result;
        }

        /// <summary>
        /// Sent as reasoning_effort when set: "low", "medium" or "high", for gpt-oss on vLLM or SGLang and other reasoning
        /// models. Lower thinks less and leaves more of llm.maxOutputTokens for the answer. null leaves it out, but for DeepSeek
        /// V4.1, which gets what its makers have as the default ("high"; "low", "max" and a number from 1 to 100 work too), and
        /// GLM-5.3, which gets "high" ("low" and "max" work too): left alone it thinks at "max", made for replies of 65,536 tokens.
        /// </summary>
        public string? ReasoningEffort { get; set; }

        /// <summary>
        /// Send gpt-oss's end tokens (&lt;|return|&gt;, &lt;|endoftext|&gt;, &lt;|call|&gt;) as stop_token_ids, for vLLM and SGLang.
        /// null (default): when the model name contains gpt-oss, and after the server failed to parse gpt-oss output
        /// ("Unexpected token 200012 while expecting start token 200006"). false: never.
        /// </summary>
        public bool? HarmonyStopTokens { get; set; }

        /// <summary>
        /// A stronger model that takes over a request the main one is stuck in, for the rest of that request (or goal): what
        /// differs from these settings, e.g. {"model": "qwen3-coder-480b"}. null: none.
        /// </summary>
        public JsonObject? Escalation { get; set; }

        /// <summary>
        /// A model that sees pictures and describes those attached to a request, when the main one cannot see them: what differs
        /// from these settings, e.g. {"model": "qwen3-vl-8b"}. null: none.
        /// </summary>
        public JsonObject? VisionModel { get; set; }

        /// <summary>These settings for <see cref="VisionModel"/>, or null without one.</summary>
        public LlmOptions? ForPictures()
        {
            if (VisionModel is null) return null;
            var options = With(VisionModel);
            options.Vision = true; // that is what it is for
            return options;
        }

        /// <summary>Extra request body fields merged into every request, e.g. {"top_k": 20} or chat_template_kwargs.</summary>
        public JsonObject? ExtraBody { get; set; }

        public bool IsTextToolMode => string.Equals(ToolMode, "text", StringComparison.OrdinalIgnoreCase);
    }
}
