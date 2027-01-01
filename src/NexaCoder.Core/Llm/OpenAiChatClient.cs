using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using NexaCoder.Core.Config;
namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Streaming client for OpenAI-compatible /v1/chat/completions servers
    /// (llama.cpp llama-server, Ollama, LM Studio, vLLM, SGLang).
    /// </summary>
    public sealed class OpenAiChatClient : ILlmClient, IDisposable
    {
        readonly HttpClient _http;
        readonly LlmOptions _options;

        public OpenAiChatClient(LlmOptions options, HttpMessageHandler? handler = null) : this(options, handler, false) { }

        public OpenAiChatClient(LlmOptions options, HttpMessageHandler? handler, bool forbidRedirects)
        {
            _options = options;
            var policy = CompanyPolicy.Current;
            _http = new HttpClient(UnderPolicy(handler ?? CreateHandler(options, forbidRedirects || policy.LimitsLlmServers), options, policy), disposeHandler: true)
            {
                // Generation can take minutes; idle time is limited per read instead (IdleTimeoutSeconds).
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        public LlmOptions Options => _options;

        public void Dispose() => _http.Dispose();

        /// <summary>The tokens that end a gpt-oss (harmony) turn: &lt;|return|&gt;, &lt;|endoftext|&gt;, &lt;|call|&gt;.</summary>
        public static readonly IReadOnlyList<int> HarmonyStopTokenIds = new[] { 200002, 199999, 200012 };

        // vLLM's harmony parser, when gpt-oss wrote past the end of a message: "Unexpected token 200012 while expecting start token 200006".
        static readonly Regex HarmonyErrorPattern = new(@"while expecting start token|HarmonyError", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // A server that takes only the OpenAI API's fields: "Unrecognized request argument supplied: top_k".
        static readonly Regex SamplingFieldError = new(@"top_k|repetition_penalty", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Set once the server refused top_k or repetition_penalty: they are left out from then on.</summary>
        bool _openAiFieldsOnly;

        static readonly Regex SeedError = new(@"\bseed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Set once the server refused seed: it is left out from then on.</summary>
        bool _noSeed;

        // How often a request was sent already, by the hash of its text.
        readonly Dictionary<int, int> _sent = new();

        static readonly Regex EffortError = new(@"reasoning_effort", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Set once the server refused DeepSeek's effort as a number: llm.reasoningEffort goes out as it is set from then on.</summary>
        bool _plainEffort;

        /// <summary>Set once the server failed on tool_choice "required": it is left out from then on.</summary>
        bool _noRequiredTool;

        /// <summary>Set once the server failed on response_format: it is left out from then on.</summary>
        bool _noJsonSchema;

        /// <summary>Set once the server refused the fields of <see cref="ChatRequest.ThinkLess"/>: they are left out from then on.</summary>
        bool _noThinkLess;

        /// <summary>Whether requests carry <see cref="HarmonyStopTokenIds"/> as stop_token_ids (see <see cref="LlmOptions.HarmonyStopTokens"/>).</summary>
        public bool SendsHarmonyStopTokens => _options.HarmonyStopTokens ?? SamplingPresets.IsGptOss(_options.Model);

        /// <summary>Google AI's OpenAI-compatible endpoint (Gemini): its model names and the fields it takes differ a little.</summary>
        bool IsGoogle => Endpoint("models").Host.EndsWith("googleapis.com", StringComparison.OrdinalIgnoreCase);

        /// <summary>Z.ai's own server (GLM), whose API has no chat_template_kwargs.</summary>
        bool IsZaiServer => Endpoint("models").Host is var host && (host.EndsWith("z.ai", StringComparison.OrdinalIgnoreCase) || host.EndsWith("bigmodel.cn", StringComparison.OrdinalIgnoreCase));

        /// <summary>DeepSeek's own server. Its API has other fields for thinking than vLLM, and no seed, json_schema or, while thinking, tool_choice.</summary>
        bool IsDeepSeekServer => Endpoint("models").Host.EndsWith("deepseek.com", StringComparison.OrdinalIgnoreCase);

        public async Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    try
                    {
                        return await StreamCompletionAsync(request, observer, cancellationToken);
                    }
                    catch (LlmException ex) when (!ex.PartialResponse && !RefusesImages(request, ex) && LeaveOutRefusedField(request, ex))
                    {
                        // Once more without the field; each can be left out only once, so this ends.
                    }
                }
            }
            catch (LlmException ex) when (!ex.PartialResponse && HarmonyErrorPattern.IsMatch(ex.Message))
            {
                throw HarmonyFailure(ex);
            }
            catch (LlmException ex) when (!ex.PartialResponse && RefusesImages(request, ex))
            {
                throw new LlmException(
                    ex.Message + $" (the conversation has a picture in it. If {_options.Model} cannot see pictures, set llm.vision to false: they are then left out. " +
                    "'nexacoder imagecheck' tries it. A server may also limit how many pictures a request holds; vLLM: --limit-mm-per-prompt)",
                    ex.StatusCode, ex) { RefusedPictures = true };
            }
        }

        internal static readonly Regex ImageError = new(@"image|multi-?\s?modal|vision", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The server refused the request, and its message is about the pictures in it.</summary>
        bool RefusesImages(ChatRequest request, LlmException ex) =>
            _options.SeesImages && ex.StatusCode is 400 or 415 or 422 or 500 or 501 && ImageError.IsMatch(ex.Message) && request.Messages.Any(m => m.Images is { Count: > 0 });

        /// <summary>After an error that an optional field may have caused: leaves that field out from now on. False when there is none to leave out.</summary>
        bool LeaveOutRefusedField(ChatRequest request, LlmException ex)
        {
            bool invalid = ex.StatusCode is 400 or 422;

            // The model's recommended top_k and repetition_penalty are not part of the OpenAI API.
            if (!_openAiFieldsOnly && invalid && SamplingFieldError.IsMatch(ex.Message)) return _openAiFieldsOnly = true;
            if (!_noSeed && invalid && _options.Seed is not null && SeedError.IsMatch(ex.Message)) return _noSeed = true;
            if (!_plainEffort && invalid && NumberedEffort() is not null && EffortError.IsMatch(ex.Message)) return _plainEffort = true;
            if (request.ThinkLess && !_noThinkLess && invalid && !ex.IsContextOverflow && !ex.IsOutOfMemory &&
                (!SamplingPresets.IsGlm52(_options.Model) ||
                 (UsesGlm52AdaptiveEffort && (EffortError.IsMatch(ex.Message) || ex.Message.IndexOf("chat_template_kwargs", StringComparison.OrdinalIgnoreCase) >= 0))))
                return _noThinkLess = true;

            if (request.JsonSchema is not null && !_noJsonSchema && RefusesField(ex)) return _noJsonSchema = true;

            // Servers without guided decoding refuse tool_choice "required", or fail on it: the note asks for the call anyway.
            if (SendsRequiredTool(request) && RefusesField(ex)) return _noRequiredTool = true;
            return false;
        }

        bool SendsRequiredTool(ChatRequest request) => request.RequireTool && !_noRequiredTool && request.Tools.Count > 0 && !_options.IsTextToolMode && !IsDeepSeekServer;

        /// <summary>An error that a field of the request may have caused; the same request without it is worth a try.</summary>
        static bool RefusesField(LlmException ex) => ex.StatusCode is 400 or 422 or 500 or 501 && !ex.IsContextOverflow && !ex.IsOutOfMemory && !HarmonyErrorPattern.IsMatch(ex.Message);

        /// <summary>
        /// The server could not parse gpt-oss output: the model did not stop at &lt;|call|&gt; and wrote on, which vLLM's parser
        /// rejects. vLLM can drop the model's stop tokens, so they are sent with every request from now on. Whether the model
        /// writes past the end depends on sampling, so the error is marked as worth retrying.
        /// </summary>
        LlmException HarmonyFailure(LlmException ex)
        {
            if (!SendsHarmonyStopTokens && _options.HarmonyStopTokens is null)
            {
                _options.HarmonyStopTokens = true;
                return new LlmException(
                    ex.Message + " (the server could not parse gpt-oss output; NexaCoder now sends stop_token_ids so the model stops after a tool call)",
                    null, ex);
            }

            return new LlmException(
                ex.Message + " (the server could not parse gpt-oss output. If this keeps failing: on the server, add 200012 to eos_token_id in the model's " +
                "generation_config.json or update vLLM; or set llm.toolMode to \"text\")",
                null, ex);
        }

        public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Endpoint("models"));
            AddAuth(req);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var resp = await _http.SendAsync(req, timeout.Token);
                using var abort = timeout.Token.Register(() => resp.Dispose());
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode) throw new LlmException($"HTTP {(int)resp.StatusCode}: {Shorten(body, 400)}", (int)resp.StatusCode);
                var ids = new List<string>();
                if (JsonNode.Parse(body)?["data"] is JsonArray data)
                {
                    // Google AI lists "models/gemini-2.5-flash", while chat takes the name as llm.model has it, without the prefix.
                    foreach (var m in data)
                    {
                        if (m?["id"] is not JsonValue v || !v.TryGetValue<string>(out var id)) continue;
                        if (IsGoogle && id.StartsWith("models/", StringComparison.Ordinal)) id = id.Substring("models/".Length);
                        ids.Add(id);
                    }
                }

                return ids;
            }
            catch (HttpRequestException ex)
            {
                throw new LlmException($"Cannot reach {_options.BaseUrl}: {ex.Message}", null, ex);
            }
            catch (Exception ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested && ex is not LlmException)
            {
                throw new LlmException($"{_options.BaseUrl}/models did not answer within 30s.");
            }
        }

        /// <summary>
        /// The context size the server runs the model with, or null when it does not say. Ollama tells it only for a model in memory,
        /// so ask after a request.
        /// </summary>
        public async Task<ServerContext?> ServerContextAsync(CancellationToken cancellationToken)
        {
            if (IsGoogle) return null;
            var root = _options.BaseUrl.TrimEnd('/');
            if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root.Substring(0, root.Length - "/v1".Length);
            foreach (var place in ServerContext.Places)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(root + place.Path));
                AddAuth(req);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    using var resp = await _http.SendAsync(req, timeout.Token);
                    using var abort = timeout.Token.Register(() => resp.Dispose());
                    if (!resp.IsSuccessStatusCode) continue;
                    if (place.Read(await resp.Content.ReadAsStringAsync(), _options.Model) is { } found) return found;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Not an address of this server: another one may tell.
                }
            }

            return null;
        }

        async Task<ChatResponse> StreamCompletionAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
        {
            observer ??= NullStreamObserver.Instance;
            var body = BuildRequestBody(request, stream: true);
            NextSeed(body);
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint("chat/completions"))
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            AddAuth(req);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Headers.ExpectContinue = false; // .NET Framework would otherwise wait for "100 Continue" first

            var idleSpan = TimeSpan.FromSeconds(Math.Max(5, _options.IdleTimeoutSeconds));
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var flow = new Flow(idleSpan, LostAfter, request.Tools.Count == 0 ? 0 : request.MaxTokens ?? _options.ReservedOutputTokens, _options.StreamPauseSeconds, Signs, MonotonicClock);
            flow.Arm(idle, flow.Waiting);
            ResponseAccumulator? acc = null;
            try
            {
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token);

                // .NET Framework reads take no cancellation token: disposing the response aborts a blocked read.
                using var abort = idle.Token.Register(() => resp.Dispose());
                try
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        var error = await resp.Content.ReadAsStringAsync();
                        throw new LlmException($"HTTP {(int)resp.StatusCode}: {ExtractError(error)}", (int)resp.StatusCode);
                    }

                    acc = new ResponseAccumulator(observer, body);
                    using var stream = await resp.Content.ReadAsStreamAsync();
                    if (resp.Content.Headers.ContentType?.MediaType == "application/json")
                    {
                        // The server ignored "stream": true.
                        using var reader = new StreamReader(stream, Encoding.UTF8);
                        var json = await reader.ReadToEndAsync();
                        acc.AddRaw(json);
                        Dispatch(json, acc);
                    }
                    else
                    {
                        try
                        {
                            await ReadEventStreamAsync(stream, acc, idle, idleSpan, flow);
                        }
                        catch (Exception ex) when (acc.HasTerminal && !cancellationToken.IsCancellationRequested && ex is not LlmException)
                        {
                            // The finish_reason was there, so the reply is complete: usage and [DONE] are not waited for longer,
                            // and a connection that lost them does not take it away again.
                        }

                        // Closing a response that is not read to its end can wait for the rest of it on .NET Framework.
                        if (acc.Stopped) idle.Cancel();
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (acc.ServerGaveUp is { } gaveUp) throw new LlmException($"The LLM server broke off the reply (finish_reason {gaveUp}).");
                    Signs.Answered();
                    bool thinkingOff = body["chat_template_kwargs"]?["enable_thinking"] is JsonValue on && on.TryGetValue<bool>(out var thinks) && !thinks;
                    return acc.Build(request.Tools.Count == 0 ? Array.Empty<string>() : request.KnownToolNames ?? request.Tools.Select(t => t.Name).ToList(), thinkingOff);
                }
                catch (Exception ex) when (idle.IsCancellationRequested && ex is not LlmException && ex is not OperationCanceledException)
                {
                    // The read failed because the response was disposed on timeout or cancellation.
                    throw new OperationCanceledException(idle.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (flow.MissesSigns is { } every)
                {
                    Signs.GaveUp();
                    throw new LlmException($"Nothing came from the LLM server for {flow.Waiting.TotalSeconds:0}s, not even the sign that it is working, which it gives every {every.TotalSeconds:0}s. The connection was probably lost on the way.", null, null, partialResponse: acc?.HasProgress == true);
                }

                if (flow.Waiting < idleSpan)
                    throw new LlmException($"The reply stopped arriving in the middle: nothing came for {flow.Waiting.TotalSeconds:0}s after it had been flowing. The connection was probably lost on the way{(_options.StreamPauseSeconds > 0 ? " (llm.streamPauseSeconds)" : "")}.", null, null, partialResponse: true);
                throw new LlmException($"No progress from the LLM server for {idleSpan.TotalSeconds:0}s (llm.idleTimeoutSeconds).", null, null, partialResponse: acc?.HasProgress == true);
            }
            catch (HttpRequestException ex)
            {
                throw new LlmException($"Cannot reach the LLM server at {_options.BaseUrl}: {ex.Message}", null, ex, partialResponse: acc?.HasProgress == true);
            }
            catch (LlmException ex) when (acc?.HasProgress == true && ex.IsTransient && !cancellationToken.IsCancellationRequested)
            {
                throw new LlmException(ex.Message, ex.StatusCode, ex, partialResponse: true);
            }
            catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LlmException($"Connection to the LLM server was interrupted: {ex.Message}", null, ex, partialResponse: acc?.HasProgress == true);
            }
        }

        /// <summary>
        /// Signs of life without any text (": keep-alive", empty deltas) prolong the wait up to this many times
        /// llm.idleTimeoutSeconds: a slow server sends them while it reads a long prompt, a stuck one for ever.
        /// </summary>
        internal int KeepAliveSpans { get; set; } = 4;

        /// <summary>A reply that was flowing and then is silent for so long will not go on.</summary>
        internal TimeSpan LostAfter { get; set; } = TimeSpan.FromSeconds(60);

        internal SignsOfLife Signs { get; } = new();

        // Use a monotonic elapsed clock, not wall-clock UTC, for all observed streaming deadlines.
        internal Func<TimeSpan> MonotonicClock { get; set; } = () => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

        /// <summary>
        /// How long to wait for the next piece of a reply. Before the first one a server may read a long prompt for minutes. Once they
        /// come, silence means that the connection was lost on the way (a VPN, a proxy): the server had long finished, and NexaCoder
        /// waited for five minutes. Only a tool call may be held back until it is whole, so with tools the wait covers the output that is left.
        /// All this is shorter with a server that gives signs of life.
        /// </summary>
        sealed class Flow
        {
            const int Enough = 10; // pieces that tell how fast they come
            readonly TimeSpan _idle, _lost;
            readonly TimeSpan? _pause;
            readonly int _maxTokens;
            readonly Func<TimeSpan> _clock;
            TimeSpan? _first;
            TimeSpan _deadline;
            readonly SignsOfLife _signs;
            readonly SignsOfLife.Count _count = new();
            TimeSpan? _lastLine;
            int _pieces;

            /// <param name="maxTokens">The longest reply when it may call tools, 0 when it cannot.</param>
            /// <param name="pauseSeconds">llm.streamPauseSeconds: the longest pause once the reply has begun, 0 when it is to be found out here.</param>
            public Flow(TimeSpan idle, TimeSpan lost, int maxTokens, int pauseSeconds, SignsOfLife signs, Func<TimeSpan> clock)
            {
                if (pauseSeconds > 0) _pause = TimeSpan.FromSeconds(Math.Min(idle.TotalSeconds, Math.Max(5, pauseSeconds)));
                _idle = idle;
                _lost = lost;
                _maxTokens = maxTokens;
                _signs = signs;
                _clock = clock;
                Wait(idle);
            }

            public TimeSpan Waiting { get; private set; }
            public TimeSpan Now => _clock();
            public bool Expired => Now >= _deadline;

            // CancelAfter is a wakeup mechanism; a delayed timer callback is not permission to accept a late line.
            public void Arm(CancellationTokenSource idle, TimeSpan wait)
            {
                _deadline = Now + wait;
                idle.CancelAfter(wait);
            }

            /// <summary>How far apart the signs of life are, when it is them that are waited for; else null.</summary>
            public TimeSpan? MissesSigns { get; private set; }

            /// <summary>Waits so long for the next line, or for the next sign of life when that is due sooner.</summary>
            TimeSpan Wait(TimeSpan most)
            {
                MissesSigns = _signs.Every(_pieces > 0) is { } every && SignsOfLife.Wait(every, _lost) < most ? every : null;
                return Waiting = MissesSigns is { } missed ? SignsOfLife.Wait(missed, _lost) : most;
            }

            /// <summary>The wait ends because the reply makes no progress, whatever signs of life come.</summary>
            public void Stuck() => (MissesSigns, Waiting) = (null, _idle);

            public TimeSpan Next()
            {
                var now = Now;
                _first ??= now;
                _lastLine = now;
                _pieces++;
                if (_pause is { } pause) return Wait(pause);
                if (_pieces < Enough) return Wait(_idle);
                double each = (now - _first.Value).TotalSeconds / (_pieces - 1);
                double wait = Math.Max(_lost.TotalSeconds, 40 * each);
                if (_maxTokens > 0) wait = Math.Max(wait, 30 + 1.5 * each * Math.Max(0, _maxTokens - _pieces));
                return Wait(wait < _idle.TotalSeconds ? TimeSpan.FromSeconds(wait) : _idle);
            }

            /// <summary>The server says that it is there, without a piece of the reply.</summary>
            public TimeSpan Alive() => Wait(_pieces > 0 && _pause is { } pause ? pause : _idle);

            /// <summary>The line that came is only that: a sign of life.</summary>
            public void Sign()
            {
                var now = Now;
                // Latency from request startup to first line is not evidence of an inter-sign cadence.
                if (_lastLine is { } previous) _signs.Seen(_count, _pieces > 0, now - previous);
                _lastLine = now;
            }
        }

        async Task ReadEventStreamAsync(Stream stream, ResponseAccumulator acc, CancellationTokenSource idle, TimeSpan idleSpan, Flow flow)
        {
            var longest = TimeSpan.FromTicks(idleSpan.Ticks * Math.Max(1, KeepAliveSpans));
            var lastProgress = flow.Now;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (true)
            {
                // Observe transport cadence without waiting for a busy caller/UI synchronization context.
                // Stream observers marshal presentation themselves; callbacks remain ordered within a response.
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                // A read may still return buffered data as the response is disposed, or a timer callback
                // may be delayed. Do not reset an already-expired observed deadline with that data.
                if (idle.IsCancellationRequested || flow.Expired)
                {
                    if (acc.HasTerminal)
                    {
                        // The terminal was accepted on time; do not wait for optional usage/[DONE].
                        idle.Cancel();
                        return;
                    }
                    Expire();
                }
                if (line is null)
                {
                    if (acc.HasTerminal) return;
                    idle.Token.ThrowIfCancellationRequested(); // the response was closed here: a read of it can end as if the reply were over
                    throw new LlmException("The LLM server ended the reply in the middle (no finish_reason, no [DONE]).", null, null,
                        partialResponse: acc.HasProgress);
                }

                if (line.Length == 0) continue; // the end of an event
                bool comment = line[0] == ':';
                if (comment) flow.Sign();
                WaitOn();
                if (comment) continue;
                acc.AddRaw(line);
                int progress = acc.ProgressVersion;
                bool hadTerminal = acc.HasTerminal;

                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var payload = line.Substring(5).Trim();
                    if (payload == "[DONE]") return;
                    if (payload.Length > 0) Dispatch(payload, acc);
                    if (acc.StopRepetition()) return;
                }
                // Some servers write a bare JSON error line instead of an SSE event.
                else if (line[0] == '{') Dispatch(line, acc);

                if (!hadTerminal && acc.HasTerminal)
                    flow.Arm(idle, TimeSpan.FromSeconds(Math.Min(5, idleSpan.TotalSeconds)));
                else if (!acc.HasTerminal && acc.ProgressVersion != progress)
                {
                    lastProgress = flow.Now;
                    flow.Arm(idle, flow.Next());
                }
                else if (!acc.HasTerminal)
                {
                    flow.Sign();
                    WaitOn();
                }
            }

            void Expire()
            {
                idle.Cancel();
                throw new OperationCanceledException(idle.Token);
            }

            void WaitOn()
            {
                if (acc.HasTerminal) return;
                var left = longest - (flow.Now - lastProgress);
                if (left <= TimeSpan.Zero) { flow.Stuck(); Expire(); }
                var alive = flow.Alive();
                if (left < alive) flow.Stuck();
                flow.Arm(idle, left < alive ? left : alive);
            }
        }

        static void Dispatch(string json, ResponseAccumulator acc)
        {
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(json);
            }
            catch (JsonException)
            {
                return; // tolerate keep-alive noise
            }

            if (node is null) return;
            if (node["error"] is { } error)
            {
                var message = error is JsonObject eo ? eo["message"]?.ToString() ?? eo.ToJsonString() : error.ToString();
                throw new LlmException("LLM server error: " + message);
            }

            acc.AddChunk(node);
        }

        internal JsonObject BuildRequestBody(ChatRequest request, bool stream)
        {
            bool textMode = _options.IsTextToolMode;
            var body = new JsonObject
            {
                ["model"] = _options.Model,
                ["messages"] = SerializeMessages(request.Messages, textMode, _options.SendsReasoning, _options.SeesImages, _options.SendsAllReasoning, onlyReasoningContent: IsDeepSeekServer || SamplingPresets.IsGlm52(_options.Model)),
                ["stream"] = stream,
            };
            if (stream && _options.StreamUsage) body["stream_options"] = new JsonObject { ["include_usage"] = true };
            int maxTokens = request.MaxTokens ?? _options.ReservedOutputTokens;
            if (maxTokens > 0) body["max_tokens"] = maxTokens;
            var sampling = _options.EffectiveSampling();
            if (sampling.Temperature is double t) body["temperature"] = request.Varied ? Math.Max(0.7, t) : t;
            if (sampling.TopP is double topP) body["top_p"] = topP;

            // Not part of the OpenAI API: vLLM and SGLang take both, llama.cpp top_k; Google's endpoint refuses unknown fields.
            if (!IsGoogle && !_openAiFieldsOnly)
            {
                if (sampling.TopK is int topK) body["top_k"] = topK;
                if (sampling.RepetitionPenalty is double penalty) body["repetition_penalty"] = penalty;
            }

            if (SentSeed is long seed) body["seed"] = seed;
            if (NumberedEffort() is int number && !_plainEffort) body["reasoning_effort"] = number;
            else if (!string.IsNullOrWhiteSpace(_options.ReasoningEffort)) body["reasoning_effort"] = _options.ReasoningEffort!.Trim().ToLowerInvariant();

            // vLLM can drop gpt-oss's stop tokens: the model then writes past a tool call, and the server cannot parse the reply.
            if (SendsHarmonyStopTokens) body["stop_token_ids"] = new JsonArray(HarmonyStopTokenIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());

            if (!textMode && request.Tools.Count > 0)
            {
                body["tools"] = SerializeTools(request.Tools);
                if (_options.ParallelToolCalls is bool p) body["parallel_tool_calls"] = p;
                if (SendsRequiredTool(request))
                {
                    body["tool_choice"] = request.RequiredToolName is { } only && request.Tools.Any(t => t.Name == only)
                        ? new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = only } }
                        : "required";
                }
            }

            if (request.JsonSchema is not null && !_noJsonSchema && !IsDeepSeekServer)
            {
                body["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["name"] = "answer", ["strict"] = true, ["schema"] = request.JsonSchema.DeepClone() },
                };
            }

            if (_options.ExtraBody is not null)
            {
                foreach (var (key, value) in _options.ExtraBody) body[key] = value?.DeepClone();
            }

            if (SamplingPresets.IsGlm53(_options.Model) && !IsZaiServer) SetGlmThinking(body);
            if (SamplingPresets.IsMuseGlimmer(_options.Model)) SetMuseThinking(body);
            if (request.ThinkLess && !_noThinkLess) ThinkLess(body);

            return body;
        }

        /// <summary>
        /// The seed of the first request, or null when none is sent: Google's, DeepSeek's and Z.ai's servers do not list the field.
        /// </summary>
        public long? SentSeed => IsGoogle || IsDeepSeekServer || IsZaiServer || _noSeed ? null : _options.Seed;

        /// <summary>What is sent about thinking without being set, for 'nexacoder ping'; null when nothing is.</summary>
        public string? DescribeThinking()
        {
            var body = BuildRequestBody(new ChatRequest { Messages = Array.Empty<ChatMessage>() }, stream: true);
            var effort = body["reasoning_effort"] ?? body["chat_template_kwargs"]?["reasoning_effort"];
            var parts = new List<string>();
            if (effort is not null) parts.Add("effort " + effort);
            if (_options.SendsReasoning) parts.Add(_options.SendsAllReasoning ? "the reasoning of every reply is sent back" : "reasoning is sent back with tool calls");
            return parts.Count == 0 ? null : string.Join(", ", parts) + " (llm.reasoningEffort, llm.sendReasoning)";
        }

        /// <summary>
        /// The same request once more (a vote, or a reply that was of no use) gets the next seed: with the same one it would get
        /// the same reply.
        /// </summary>
        void NextSeed(JsonObject body)
        {
            if (body["seed"] is not JsonValue value || !long.TryParse(value.ToJsonString(), out var seed)) return;
            int hash = body.ToJsonString().GetHashCode();
            _sent.TryGetValue(hash, out int before);
            _sent[hash] = before + 1;
            if (before > 0) body["seed"] = seed + before;
        }

        /// <summary>
        /// DeepSeek V4.1's effort as the number it means to its makers, for other servers than theirs: vLLM reads "high" as 50
        /// and is at 50 when nothing is sent, DeepSeek at 75. null for other models and when it is set to something else.
        /// </summary>
        int? NumberedEffort()
        {
            if (!SamplingPresets.IsDeepSeek41(_options.Model) || IsDeepSeekServer) return null;
            var set = (_options.ReasoningEffort ?? "").Trim().ToLowerInvariant();
            return set switch
            {
                "" or "medium" or "high" or "xhigh" => 75,
                "minimal" or "low" => 50,
                "max" or "ultra" => 100,
                _ => int.TryParse(set, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is >= 1 and <= 100 ? n : null,
            };
        }

        /// <summary>
        /// What GLM-5.3's chat template takes: an effort it knows (any other word means "max" to it) and the reasoning of every
        /// reply kept. Values of llm.extraBody stay, but not enable_thinking false: the model thinks all the same, and SGLang
        /// then never lets it stop.
        /// </summary>
        void SetGlmThinking(JsonObject body)
        {
            var template = TemplateValues(body);
            if (template["enable_thinking"]?.ToJsonString() == "false") template.Remove("enable_thinking");
            body.Remove("reasoning_effort");
            template["reasoning_effort"] ??= (_options.ReasoningEffort ?? "").Trim().ToLowerInvariant() switch
            {
                "minimal" or "low" => "low",
                "xhigh" or "max" => "max",
                _ => "high",
            };
            template["clear_thinking"] ??= !_options.SendsAllReasoning;
        }

        /// <summary>
        /// The effort under the names of both versions of Muse Glimmer; a chat template does not see the one it does not know. Only
        /// words 1.5 knows, or it answers with an error. "high" is what Meta advises for coding; 1.5 is at "xhigh" on its own, which
        /// leaves little of a small context for the answer.
        /// </summary>
        void SetMuseThinking(JsonObject body)
        {
            var set = (body["reasoning_effort"]?.ToString() ?? "").Trim().ToLowerInvariant();
            body.Remove("reasoning_effort");
            var effort = set switch
            {
                "none" or "off" or "minimal" or "low" => "low",
                "medium" => "medium",
                "xhigh" or "max" or "ultra" => "xhigh",
                _ => "high",
            };
            var template = TemplateValues(body);
            effort = (template["reasoning_effort"] ?? template["reasoning_strength"])?.ToString() ?? effort;
            template["reasoning_effort"] ??= effort;
            template["reasoning_strength"] ??= effort;
        }

        static JsonObject TemplateValues(JsonObject body)
        {
            if (body["chat_template_kwargs"] is not JsonObject template) body["chat_template_kwargs"] = template = new JsonObject();
            return template;
        }

        // Model label is not proof of the endpoint's field support. A refusal disables only this optional
        // adaptation for this client. Explicit owner effort/enable_thinking fields, including null, win.
        internal bool UsesGlm52AdaptiveEffort =>
            SamplingPresets.IsGlm52(_options.Model) && !_noThinkLess && string.IsNullOrWhiteSpace(_options.ReasoningEffort) &&
            (_options.ExtraBody is not JsonObject extra ||
             (!extra.ContainsKey("reasoning_effort") &&
              (!extra.ContainsKey("chat_template_kwargs") ||
               (extra["chat_template_kwargs"] is JsonObject template &&
                !template.ContainsKey("reasoning_effort") && !template.ContainsKey("enable_thinking")))));

        void ThinkLess(JsonObject body)
        {
            if (SamplingPresets.IsGlm52(_options.Model))
            {
                // The 5.2 template maps all other effort words, including "low", to max.
                // Keep thinking on for tool work; do not force a server option on ordinary turns.
                if (UsesGlm52AdaptiveEffort) TemplateValues(body)["reasoning_effort"] = "high";
                return;
            }

            if (SamplingPresets.IsGlm53(_options.Model))
            {
                if (IsZaiServer) body["reasoning_effort"] = "low";
                else TemplateValues(body)["reasoning_effort"] = "low"; // it cannot be turned off
                return;
            }

            if (SamplingPresets.IsMuseGlimmer(_options.Model))
            {
                var template = TemplateValues(body);
                foreach (var name in new[] { "reasoning_effort", "reasoning_strength" }) template[name] = "low"; // it cannot be turned off
                return;
            }

            if (SamplingPresets.IsDeepSeek4(_options.Model))
            {
                // Off altogether, so without an effort: vLLM's template switch, or the field of DeepSeek's own server.
                body.Remove("reasoning_effort");
                if (IsDeepSeekServer)
                {
                    body["thinking"] = new JsonObject { ["type"] = "disabled" };
                    return;
                }

                if (body["chat_template_kwargs"] is JsonObject template)
                {
                    foreach (var name in new[] { "thinking", "reasoning_effort" }) template.Remove(name); // the first has to agree with enable_thinking
                }
            }

            // gpt-oss and Gemini cannot turn thinking off, only down. For other models an effort is lowered when one was set;
            // on its own the field could turn thinking on, or be refused.
            bool effortOnly = IsGoogle || SamplingPresets.IsGptOss(_options.Model);
            if (body["reasoning_effort"] is { } set ? set.ToString() is "medium" or "high" or "xhigh" : effortOnly) body["reasoning_effort"] = "low";
            if (effortOnly) return;
            TemplateValues(body)["enable_thinking"] = false;
        }

        /// <summary>
        /// Converts history to the wire format. Tool calls that the model wrote as text are sent back as text,
        /// and their results as a user message, because such servers often reject tool roles.
        /// Consecutive user messages are merged: many chat templates require strict alternation.
        /// With <paramref name="sendReasoning"/>, the model's reasoning goes back on its messages since the last user message:
        /// gpt-oss needs it between tool calls, while reasoning from earlier requests only takes room (OpenAI, Qwen3).
        /// </summary>
        internal static JsonArray SerializeTools(IReadOnlyList<ToolDefinition> tools)
        {
            var array = new JsonArray();
            foreach (var tool in tools)
            {
                array.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = tool.Parameters.DeepClone(),
                    },
                });
            }

            return array;
        }

        /// <summary>
        /// The arguments of an earlier call as the JSON object they have to be: vLLM parses them again for the chat template, and
        /// refuses every request of the conversation once one of them is not valid.
        /// </summary>
        static string ValidArguments(string arguments)
        {
            try
            {
                using var document = JsonDocument.Parse(arguments);
                if (document.RootElement.ValueKind == JsonValueKind.Object) return arguments;
            }
            catch (JsonException)
            {
                // Repaired below.
            }

            try
            {
                return LenientJson.Write(LenientJson.ParseObject(arguments));
            }
            catch (JsonException)
            {
                return LenientJson.Write(new JsonObject { ["invalid_json"] = arguments });
            }
        }

        /// <param name="everyReply">The reasoning of all replies, not only of those since the last user message (DeepSeek V4).</param>
        /// <param name="onlyReasoningContent">Without the field "reasoning", which only vLLM and SGLang know.</param>
        internal static JsonArray SerializeMessages(IReadOnlyList<ChatMessage> messages, bool textMode, bool sendReasoning, bool sendImages = true, bool everyReply = false, bool onlyReasoningContent = false)
        {
            var list = new List<JsonObject>(messages.Count);
            int lastUser = -1;
            for (int j = messages.Count - 1; j >= 0; j--)
            {
                if (messages[j].Role == Roles.User) { lastUser = j; break; }
            }

            for (int i = 0; i < messages.Count; i++)
            {
                var m = messages[i];
                switch (m.Role)
                {
                    case Roles.Assistant:
                    {
                        bool asText = textMode || m.TextToolCalls;
                        var a = new JsonObject { ["role"] = Roles.Assistant };
                        if (asText || m.ToolCalls is not { Count: > 0 })
                        {
                            a["content"] = m.RawContent ?? m.Content ?? "";
                        }
                        else
                        {
                            a["content"] = m.Content ?? "";
                            var calls = new JsonArray();
                            foreach (var tc in m.ToolCalls)
                            {
                                var call = new JsonObject
                                {
                                    ["id"] = tc.Id,
                                    ["type"] = "function",
                                    ["function"] = new JsonObject { ["name"] = tc.Name, ["arguments"] = ValidArguments(tc.Arguments) },
                                };
                                if (tc.Extra is not null)
                                {
                                    foreach (var field in tc.Extra)
                                    {
                                        if (!call.ContainsKey(field.Key)) call[field.Key] = field.Value?.DeepClone();
                                    }
                                }

                                calls.Add(call);
                            }

                            a["tool_calls"] = calls;
                        }

                        if (sendReasoning && (everyReply || i > lastUser) && !string.IsNullOrEmpty(m.Reasoning))
                        {
                            // vLLM and SGLang read "reasoning" (newer) or "reasoning_content"; llama.cpp reads reasoning_content.
                            if (!onlyReasoningContent) a["reasoning"] = m.Reasoning;
                            a["reasoning_content"] = m.Reasoning;
                        }
                        else if (sendReasoning && everyReply)
                        {
                            a["reasoning_content"] = ""; // from another model, or dropped to save room: the field has to be there
                        }

                        list.Add(a);

                        if (asText && m.ToolCalls is { Count: > 0 })
                        {
                            var sb = new StringBuilder();
                            while (i + 1 < messages.Count && messages[i + 1].Role == Roles.Tool)
                            {
                                var t = messages[++i];
                                sb.Append("<tool_response name=\"").Append(t.ToolName).Append("\">\n")
                                  .Append(t.Content).Append("\n</tool_response>\n");
                            }

                            if (sb.Length > 0) list.Add(new JsonObject { ["role"] = Roles.User, ["content"] = sb.ToString().TrimEnd() });
                        }

                        break;
                    }

                    case Roles.Tool:
                        list.Add(new JsonObject
                        {
                            ["role"] = Roles.Tool,
                            ["tool_call_id"] = m.ToolCallId,
                            ["content"] = m.Content ?? "",
                        });
                        break;

                    default:
                        list.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Images is { Count: > 0 } images ? WithImages(m.Content ?? "", images, sendImages) : m.Content ?? "" });
                        break;
                }
            }

            var merged = new JsonArray();
            JsonObject? previous = null;
            foreach (var item in list)
            {
                if (previous is not null && IsPlainUser(previous) && IsPlainUser(item))
                {
                    previous["content"] = Join(previous["content"]!, item["content"]!);
                    continue;
                }

                merged.Add(item);
                previous = item;
            }

            return merged;
        }

        /// <summary>The text, then each picture as image_url with the file in it. For a model that sees none (a second model, or after /model): a line that says so.</summary>
        static JsonNode WithImages(string text, IReadOnlyList<ChatImage> images, bool send)
        {
            if (!send) return text + "\n\n[not shown, as this model cannot see pictures: " + string.Join(", ", images.Select(i => i.Path)) + "]";
            var parts = new JsonArray();
            if (text.Length > 0) parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            foreach (var image in images) parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = image.DataUrl } });
            return parts;
        }

        /// <summary>Two contents as one: text stays text, and becomes a list of parts only when one of them has pictures.</summary>
        static JsonNode Join(JsonNode first, JsonNode second)
        {
            if (first is JsonValue && second is JsonValue) return first.GetValue<string>() + "\n\n" + second.GetValue<string>();
            var parts = new JsonArray();
            foreach (var content in new[] { first, second })
            {
                if (content is JsonArray array)
                {
                    foreach (var part in array) parts.Add(part!.DeepClone());
                }
                else
                {
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = content.GetValue<string>() });
                }
            }

            return parts;
        }

        static bool IsPlainUser(JsonObject o) => (string?)o["role"] == Roles.User;

        Uri Endpoint(string path) => new(_options.BaseUrl.TrimEnd('/') + "/" + path);

        void AddAuth(HttpRequestMessage req)
        {
            if (!string.IsNullOrEmpty(_options.ApiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }

        /// <summary>
        /// Where the company policy names the model servers, a request to another one ends here, whichever setting or command chose
        /// it; and a redirect is not followed. A proxy of the settings sees what is sent, so it has to be allowed like a server.
        /// </summary>
        static HttpMessageHandler UnderPolicy(HttpMessageHandler inner, LlmOptions options, CompanyPolicy policy)
        {
            if (!policy.LimitsLlmServers) return inner;
            var proxy = options.Proxy?.Trim() is { Length: > 0 } text && text.ToLowerInvariant() is not ("none" or "system") ? new Uri(text) : null;
            return new PolicyHandler(inner, uri => policy.RefuseLlm(uri) ?? (proxy is null ? null : policy.RefuseLlm(proxy, "proxy")), reason => new LlmException(reason, 403));
        }

        static HttpMessageHandler CreateHandler(LlmOptions options, bool forbidRedirects)
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = !forbidRedirects };
            var proxy = options.Proxy?.Trim();
            if (proxy is null || proxy.Length == 0 || proxy.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                handler.UseProxy = false;
            }
            else if (!proxy.Equals("system", StringComparison.OrdinalIgnoreCase))
            {
                handler.Proxy = new WebProxy(proxy);
                handler.UseProxy = true;
            }

            return handler;
        }

        static string ExtractError(string body)
        {
            try
            {
                // OpenAI, llama.cpp: {"error":{"message":...}}. Ollama: {"error":"..."}. SGLang, vLLM: {"object":"error","message":...}.
                if (JsonNode.Parse(body) is JsonObject node)
                {
                    var message = node["error"] is JsonObject eo ? eo["message"]?.ToString()
                        : node["error"]?.ToString() ?? node["message"]?.ToString();
                    if (message is { Length: > 0 }) return Shorten(message, 600);
                }
            }
            catch (JsonException)
            {
            }

            return Shorten(body, 600);
        }

        static string Shorten(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";

        sealed class ToolCallBuilder
        {
            public string? Id;
            public string? Name;
            public readonly StringBuilder Arguments = new();

            /// <summary>Fields other than index, id, type and function, e.g. Gemini's extra_content (see <see cref="ToolCall.Extra"/>).</summary>
            public JsonObject? Extra;
        }

        sealed class ResponseAccumulator
        {
            // The start and the end of a long reply tell the most: the first fields, and how it stopped.
            const int MaxRawPart = 30_000;

            readonly IStreamObserver _observer;
            readonly JsonObject _request;
            readonly StringBuilder _rawStart = new();
            readonly StringBuilder _rawEnd = new();
            bool _rawCut;

            public ResponseAccumulator(IStreamObserver observer, JsonObject request)
            {
                _observer = observer;
                _request = request;
                if (SamplingPresets.IsMuseGlimmer(request["model"]?.ToString())) _channels = new ChannelFilter();
            }

            public void AddRaw(string line)
            {
                if (_rawEnd.Length == 0 && _rawStart.Length + line.Length < MaxRawPart)
                {
                    _rawStart.Append(line).Append('\n');
                    return;
                }

                _rawEnd.Append(line).Append('\n');
                if (_rawEnd.Length <= MaxRawPart * 2) return;
                _rawEnd.Remove(0, _rawEnd.Length - MaxRawPart);
                _rawCut = true;
            }

            /// <summary>The request without its messages and tool descriptions, then the reply as it came.</summary>
            string RawExchange()
            {
                var settings = new JsonObject();
                foreach (var (key, value) in _request)
                {
                    settings[key] = key is "messages" or "tools" ? $"({(value as JsonArray)?.Count ?? 0} left out)" : value?.DeepClone();
                }

                return "REQUEST " + settings.ToJsonString() + "\nREPLY\n" + _rawStart + (_rawCut ? "...[middle left out]...\n" : "") + _rawEnd;
            }

            readonly ThinkFilter _think = new();
            readonly ChannelFilter? _channels;
            readonly StringBuilder _content = new();
            readonly StringBuilder _reasoning = new();
            bool _tagged; // the model itself wrote <think>
            readonly SortedDictionary<int, ToolCallBuilder> _calls = new();
            string? _finishReason;
            TokenUsage? _usage;

            const int CheckEvery = 100;
            int _checked;

            /// <summary>The finish_reason of a reply that DeepSeek's server broke off because it was too busy; the request is worth another try.</summary>
            public string? ServerGaveUp => _finishReason is "insufficient_system_resource" or "aborted" ? _finishReason : null;

            /// <summary>The reply was ended here, not by the server.</summary>
            public bool Stopped { get; private set; }
            public int ProgressVersion { get; private set; }
            public bool HasProgress => ProgressVersion > 0;
            public bool HasTerminal => !string.IsNullOrWhiteSpace(_finishReason);

            /// <summary>Whether the reply only repeats itself by now; then it is cut after the first copy and ends here.</summary>
            public bool StopRepetition()
            {
                if (_calls.Count > 0) return false;
                var text = _content.Length > 0 ? _content : _reasoning;
                if (text.Length < _checked) _checked = 0; // the reasoning is over, the answer begins
                if (text.Length - _checked < CheckEvery) return false;
                _checked = text.Length;
                if ((RepeatedText.BlankEnd(text) ?? RepeatedText.FirstCopyEnd(text)) is not { } end) return false;
                text.Length = end;
                _finishReason = RepeatedText.FinishReason;
                return Stopped = true;
            }

            public void AddChunk(JsonNode chunk)
            {
                if (chunk["usage"] is JsonObject usage) _usage = ParseUsage(usage) ?? _usage;
                if (chunk["choices"] is not JsonArray choices || choices.Count == 0) return;
                var choice = choices[0];
                if (choice is null) return;
                var delta = choice["delta"] ?? choice["message"];
                if (delta is not null) AddDelta(delta);
                if (choice["finish_reason"] is JsonValue fr && fr.TryGetValue<string>(out var reason)) _finishReason = reason;
            }

            void AddDelta(JsonNode delta)
            {
                var reasoning = Str(delta["reasoning_content"]) ?? Str(delta["reasoning"]);
                if (reasoning is { Length: > 0 })
                {
                    if (!string.IsNullOrWhiteSpace(reasoning)) ProgressVersion++;
                    _reasoning.Append(reasoning);
                    _observer.OnReasoningDelta(reasoning);
                }

                var content = Str(delta["content"]);
                if (content is { Length: > 0 })
                {
                    if (!string.IsNullOrWhiteSpace(content)) ProgressVersion++;
                    if (_channels is not null)
                    {
                        var (visible, own) = _channels.Push(content);
                        Emit(("", own));
                        content = visible;
                    }

                    Emit(_think.Push(content));
                }

                if (delta["tool_calls"] is JsonArray toolCalls)
                {
                    for (int i = 0; i < toolCalls.Count; i++)
                    {
                        if (toolCalls[i] is JsonObject tc) AddToolCallDelta(tc, i);
                    }
                }
            }

            void AddToolCallDelta(JsonObject tc, int position)
            {
                var id = Str(tc["id"]);
                var fn = tc["function"];
                var name = Str(fn?["name"]);

                int index;
                if (tc["index"] is JsonValue iv && iv.TryGetValue<int>(out var explicitIndex))
                {
                    index = explicitIndex;
                }
                else if (_calls.Count == 0)
                {
                    index = position;
                }
                else
                {
                    // No index: a new id or a new name starts a new call, otherwise this continues the last one.
                    var last = _calls[_calls.Keys.Max()];
                    bool startsNew = (!string.IsNullOrEmpty(id) && id != last.Id)
                        || (!string.IsNullOrEmpty(name) && last.Name is not null && last.Arguments.Length > 0);
                    index = startsNew ? _calls.Keys.Max() + 1 : _calls.Keys.Max();
                }

                if (!_calls.TryGetValue(index, out var builder))
                {
                    builder = new ToolCallBuilder();
                    _calls[index] = builder;
                }

                int previousArgs = builder.Arguments.Length;
                string? previousId = builder.Id, previousName = builder.Name;
                if (!string.IsNullOrEmpty(id)) builder.Id = id;
                if (!string.IsNullOrEmpty(name))
                {
                    if (builder.Name is null) builder.Name = name;
                    else if (builder.Name != name) builder.Name += name;
                }

                var args = fn?["arguments"];
                if (args is JsonValue av && av.TryGetValue<string>(out var text)) builder.Arguments.Append(text);
                else if (args is JsonObject ao) builder.Arguments.Append(ao.ToJsonString());
                if (builder.Id != previousId || builder.Name != previousName ||
                    builder.Arguments.Length > previousArgs) ProgressVersion++;

                foreach (var field in tc)
                {
                    if (field.Value is null || field.Key is "index" or "id" or "type" or "function") continue;
                    builder.Extra ??= new JsonObject();
                    builder.Extra[field.Key] = field.Value.DeepClone();
                }
            }

            void Emit((string Visible, string Reasoning) part)
            {
                if (part.Reasoning.Length > 0)
                {
                    _tagged = true;
                    _reasoning.Append(part.Reasoning);
                    _observer.OnReasoningDelta(part.Reasoning);
                }

                if (part.Visible.Length > 0)
                {
                    _content.Append(part.Visible);
                    Show(Seen(part.Visible));
                }
            }

            /// <summary>
            /// Without soft hyphens: they are not seen, but a class name with one in it is found nowhere when it is copied. A small model put
            /// them into long names. Calls written as text keep theirs, as a file may have some.
            /// </summary>
            static string Seen(string text) => text.IndexOf('\u00AD') < 0 ? text : text.Replace("\u00AD", "");

            // Tool calls written as text are parsed when the response ends; the user should not watch the markup stream by.
            static readonly string[] ToolMarkers = new string[] { "<tool_call>", "<function=", "<｜DSML｜", "<|DSML|", "<atem:function_calls>", "<atem:invoke", "<|python_tag|>" };
            bool _muted;
            string _held = "";

            void Show(string text)
            {
                if (_muted) return;
                var s = _held + text;
                _held = "";
                int cut = -1;
                foreach (var marker in ToolMarkers)
                {
                    int i = s.IndexOf(marker, StringComparison.Ordinal);
                    if (i >= 0 && (cut < 0 || i < cut)) cut = i;
                }

                if (cut >= 0)
                {
                    _muted = true;
                    if (cut > 0) _observer.OnTextDelta(s.Substring(0, cut));
                    return;
                }

                // Hold back a trailing "<tool_c" until the next chunk shows whether it is a marker.
                int keep = 0;
                foreach (var marker in ToolMarkers)
                {
                    for (int len = Math.Min(marker.Length - 1, s.Length); len > keep; len--)
                    {
                        if (s.EndsWith(marker.Substring(0, len), StringComparison.Ordinal))
                        {
                            keep = len;
                            break;
                        }
                    }
                }

                _held = s.Substring((s.Length - keep));
                if (s.Length > keep) _observer.OnTextDelta(s.Substring(0, (s.Length - keep)));
            }

            /// <param name="toolNames">The tools a call written as text may name; empty when none may be called.</param>
            /// <param name="thinkingOff">The request told the model not to think (chat_template_kwargs.enable_thinking false).</param>
            public ChatResponse Build(IReadOnlyCollection<string> toolNames, bool thinkingOff)
            {
                if (_channels is not null)
                {
                    var (last, own) = _channels.Flush();
                    Emit(("", own));
                    Emit(_think.Push(last));
                }

                Emit(_think.Flush());
                if (!_muted && _held.Length > 0) _observer.OnTextDelta(_held);
                _held = "";
                var (visible, extraReasoning) = ThinkFilter.SplitUnopened(_content.ToString());
                var reasoning = _reasoning.ToString() + extraReasoning;
                var content = visible.Trim();
                string? raw = null;

                var calls = new List<ToolCall>();
                var seen = new HashSet<string>();
                foreach (var b in _calls.Values)
                {
                    var name = b.Name;
                    if (name is null || name.Length == 0) continue;
                    var id = b.Id is { Length: > 0 } given && seen.Add(given) ? given : ToolCallIds.New();
                    var args = b.Arguments.Length == 0 ? "{}" : b.Arguments.ToString();
                    calls.Add(new ToolCall(id, name, args, b.Extra));
                }

                bool fromText = false;
                if (calls.Count == 0 && toolNames.Count > 0)
                {
                    var (rest, parsed) = TextToolCallParser.Parse(content, toolNames);
                    if (parsed.Count > 0)
                    {
                        raw = content;
                        content = rest;
                        calls = parsed;
                        fromText = true;
                    }
                }

                bool recovered = false;
                if (calls.Count == 0 && content.Length == 0 && reasoning.Trim().Length > 0)
                {
                    // Nothing but reasoning: the call or the answer may be in there.
                    if (toolNames.Count > 0)
                    {
                        var found = ReasoningRecovery.Calls(reasoning, toolNames);
                        if (found.Calls.Count > 0)
                        {
                            (calls, raw, reasoning) = found;
                            fromText = recovered = true;
                        }
                    }

                    if (calls.Count == 0 && _finishReason != "length" && !Stopped && ReasoningRecovery.Answer(reasoning, thinkingOff && !_tagged) is { } answer)
                    {
                        (content, reasoning) = answer;
                        recovered = true;
                        _observer.OnTextDelta(Seen(content));
                    }
                }

                content = Seen(content);

                return new ChatResponse
                {
                    RawExchange = calls.Count == 0 && content.Length == 0 ? RawExchange() : null,
                    FromReasoning = recovered,
                    Content = content,
                    RawContent = raw,
                    Reasoning = reasoning.Length > 0 ? reasoning.Trim() : null,
                    ToolCalls = calls,
                    ToolCallsFromText = fromText,
                    FinishReason = _finishReason,
                    Usage = _usage,
                };
            }

            static TokenUsage? ParseUsage(JsonObject usage)
            {
                int prompt = Int(usage["prompt_tokens"]);
                int completion = Int(usage["completion_tokens"]);
                return prompt == 0 && completion == 0 ? null : new TokenUsage(prompt, completion, usage["prompt_tokens_details"]?["cached_tokens"] is JsonValue ? Int(usage["prompt_tokens_details"]!["cached_tokens"]) : null);
            }

            static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        }

        static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }
}
