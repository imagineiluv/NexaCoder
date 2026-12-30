using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Cli
{
    /// <summary>'ping', 'toolcheck' and 'imagecheck': verify a local server before trusting it with an agent session.</summary>
    internal static class Diagnostics
    {
        public static async Task<int> PingAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var sources = new List<string>();
            var config = CliHost.LoadConfig(options, root, sources);
            using var client = new OpenAiChatClient(config.Llm);
            Console.WriteLine($"Config: {(sources.Count > 0 ? string.Join(", ", sources) : "none (defaults)")}");
            Console.WriteLine($"Server: {config.Llm.BaseUrl}");
            Console.WriteLine($"Model:  {config.Llm.Model}");
            var why = config.Llm.Vision is null ? "llm.vision is not set: from the model's name" : "llm.vision";
            Console.WriteLine("Pictures: " + (config.Llm.SeesImages ? $"sent to the model ({why}"
                : config.Llm.ForPictures() is { } describes ? $"described by {describes.Model} (llm.visionModel" : $"not sent ({why}") + "; 'nexacoder imagecheck' tries it)");
            if (config.Llm.Escalation is { } escalation) Console.WriteLine($"When stuck: {config.Llm.With(escalation).Model} (llm.escalation; this command does not call it)");
            Console.WriteLine($"Key:    {(string.IsNullOrEmpty(config.Llm.ApiKey) ? "none" : "set (llm.apiKey or NEXACODER_API_KEY)")}");
            var sampling = config.Llm.EffectiveSampling();
            Console.WriteLine($"Sampling: {sampling.Describe()}" + (sampling.Family is { } family ? $" (recommended for {family}; llm.temperature etc. override)" : ""));
            Console.WriteLine($"Profile: {NexaCoder.Core.Agent.ModelProfile.For(config).Name} (agent.profile){(ShortTools.IsOn(config) ? ", short tool texts (agent.shortTools)" : "")}, replies up to {config.Llm.MaxOutputTokens:N0} tokens (llm.maxOutputTokens)");
            Console.WriteLine("Seed:   " + (client.SentSeed is long seed ? $"{seed} (llm.seed; the same request once more gets the next one)" : "not sent"));
            if (client.DescribeThinking() is { } thinking) Console.WriteLine("Thinking: " + thinking);
            if (SamplingPresets.IsGlm52(config.Llm.Model))
                Console.WriteLine("GLM 5.2: server context and reasoning/effort support are not inferred from the model ID; 'toolcheck' tests a synthetic roundtrip.");
            if (client.SendsHarmonyStopTokens) Console.WriteLine("        gpt-oss: requests carry stop_token_ids " + string.Join(", ", OpenAiChatClient.HarmonyStopTokenIds));

            try
            {
                var models = await client.ListModelsAsync(CancellationToken.None);
                Console.WriteLine($"GET /models: {models.Count} model(s): {string.Join(", ", models.Take(10))}");
                if (models.Count > 0 && !models.Contains(config.Llm.Model))
                {
                    Console.WriteLine($"  note: '{config.Llm.Model}' is not in the list. Set llm.model to a name from the list: llama.cpp ignores the name, most other servers need it exact.");
                }
            }
            catch (LlmException ex)
            {
                Console.WriteLine($"GET /models failed: {ex.Message}");
            }

            var sw = Stopwatch.StartNew();
            try
            {
                var response = await client.CompleteAsync(
                    new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("Reply with the single word OK.") }, MaxTokens = 512 },
                    null,
                    CancellationToken.None);
                sw.Stop();
                Console.WriteLine($"Chat: \"{Shorten(response.Content, 80)}\" in {sw.Elapsed.TotalSeconds:0.0}s" +
                                  (response.Reasoning is null ? "" : " (with reasoning)") +
                                  (response.Usage is { } u ? $", {u.PromptTokens} prompt + {u.CompletionTokens} output tokens, {u.CompletionTokens / Math.Max(0.1, sw.Elapsed.TotalSeconds):0.0} tok/s" : ", no usage reported"));
                Console.WriteLine(ServerContext.Describe(await client.ServerContextAsync(CancellationToken.None), config.Llm.ContextWindow));
                return 0;
            }
            catch (LlmException ex)
            {
                Console.WriteLine($"Chat failed: {ex.Message}");
                return 1;
            }
        }

        public static async Task<int> ToolCheckAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var config = CliHost.LoadConfig(options, root);
            var readTool = new ToolDefinition(
                "read",
                "Read a text file and return its lines.",
                Schema.Object(("path", Schema.String("File path relative to the repository root."), true)));
            var tools = new[] { readTool };
            const string task = "Use the read tool to open README.md, then tell me the title on its first line.";
            // Unique synthetic content: a guessed fixed title cannot prove that the tool result was used.
            string title = "Hello NexaCoder " + Guid.NewGuid().ToString("N").Substring(0, 8);
            string fakeFile = "    1| # " + title + "\n    2| A sample file.";
            const string system = "You are a coding agent. Use the available tools to inspect files instead of guessing.";

            Console.WriteLine($"Server: {config.Llm.BaseUrl}  model: {config.Llm.Model}  toolMode: {config.Llm.ToolMode}");

            bool adaptive = SamplingPresets.IsGlm52(config.Llm.Model) &&
                            string.Equals(config.Agent.Thinking?.Trim(), "adaptive", StringComparison.OrdinalIgnoreCase);
            if (adaptive) Console.WriteLine("GLM 5.2: the second probe step also requests adaptive thinking; a passing response does not prove the server honored the effort.");
            var native = await TryModeAsync(config.Llm, "native", system, tools, task, fakeFile, expectedTitle: title, probeLessThinking: adaptive);
            var text = native is ToolSupport.Native or ToolSupport.TextInNative
                ? ToolSupport.Skipped
                : await TryModeAsync(config.Llm, "text", system + "\n\n" + SystemPromptBuilder.TextToolInstructions(tools), tools, task, fakeFile, expectedTitle: title, probeLessThinking: adaptive);

            Console.WriteLine();
            switch (native, text)
            {
                case (ToolSupport.Native, _):
                    Console.WriteLine("Result: native tool calling works. Keep \"toolMode\": \"native\".");
                    return 0;
                case (ToolSupport.TextInNative, _):
                    Console.WriteLine("Result: the model writes tool calls as text; NexaCoder parses them, so \"native\" still works.");
                    Console.WriteLine("  For cleaner results: llama.cpp needs --jinja (and a template with tool support); check the model's chat template.");
                    return 0;
                case (_, ToolSupport.Native or ToolSupport.TextInNative):
                    Console.WriteLine("Result: use \"toolMode\": \"text\" in nexacoder.json (the server does not handle the tools field).");
                    return 0;
                default:
                    Console.WriteLine("Result: no usable tool calls. Try a model trained for tool use (e.g. Qwen2.5/3-Coder, Qwen3, gpt-oss),");
                    Console.WriteLine("  start llama.cpp with --jinja, and avoid strong KV-cache quantization (q4_0).");
                    return 1;
            }
        }

        /// <summary>Sends a picture of a number and asks for the number: a server may refuse pictures, or drop them without a word.</summary>
        public static async Task<int> ImageCheckAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var config = CliHost.LoadConfig(options, root);

            // The model that would get the picture: the main one, unless another describes pictures for it.
            var describes = config.Llm.SeesImages ? null : config.Llm.ForPictures();
            var llm = describes ?? config.Llm.Clone();
            llm.Vision = true;
            Console.WriteLine($"Server: {llm.BaseUrl}  model: {llm.Model}{(describes is null ? "" : " (llm.visionModel)")}");
            var number = PictureCheck.NewNumber();
            Console.Write($"Sending a picture of the number {number}... ");
            var answer = await PictureCheck.RunAsync(llm, number, CancellationToken.None);
            if (answer.Problem is { } problem)
            {
                Console.WriteLine($"failed: {problem}");
                Console.WriteLine("Result: the server did not take the picture. " + (answer.StatusCode is null
                    ? "Check the server first (nexacoder ping)."
                    : "The model sees no pictures, or the server was started without them (vLLM: --limit-mm-per-prompt)."));
                return 1;
            }

            Console.WriteLine($"\"{Shorten(answer.Answer, 80)}\"");
            if (answer.Sees is null)
            {
                Console.WriteLine("Result: not known: the answer is empty (a model that thinks may have run out of llm.maxOutputTokens).");
                return 1;
            }

            if (answer.Sees == false)
            {
                Console.WriteLine("Result: the number is not in the answer. The server probably drops pictures without saying so; " + (describes is null ? "leave llm.vision off." : "name another model in llm.visionModel."));
                return 1;
            }

            Console.WriteLine("Result: the model sees pictures. " + (describes is not null
                ? $"It describes attached pictures (@shot.png) for {config.Llm.Model}."
                : config.Llm.SeesImages
                ? "Attached pictures are sent to it (@shot.png)."
                : "Set \"vision\": true in \"llm\" (nexacoder.json) to send it the pictures attached to a request."));
            return 0;
        }

        internal enum ToolSupport
        {
            None,
            Native,
            TextInNative,
            Failed,
            Skipped,
        }

        internal static async Task<ToolSupport> TryModeAsync(LlmOptions baseOptions, string mode, string system, ToolDefinition[] tools, string task, string fakeFile, System.Net.Http.HttpMessageHandler? handler = null, string expectedTitle = "Hello NexaCoder", bool probeLessThinking = false)
        {
            var options = baseOptions.Clone();
            options.ToolMode = mode;
            using var client = new OpenAiChatClient(options, handler);
            Console.Write($"[{mode}] request with one tool... ");
            var messages = new List<ChatMessage> { ChatMessage.System(system), ChatMessage.User(task) };
            ChatResponse first;
            var sw = Stopwatch.StartNew();
            try
            {
                first = await client.CompleteAsync(new ChatRequest { Messages = messages, Tools = tools }, null, CancellationToken.None);
            }
            catch (LlmException ex)
            {
                Console.WriteLine($"failed: {ex.Message}");
                return ToolSupport.Failed;
            }

            if (first.ToolCalls.Count == 0)
            {
                Console.WriteLine($"no tool call ({sw.Elapsed.TotalSeconds:0.0}s). Reply: \"{Shorten(first.Content, 120)}\"");
                return ToolSupport.None;
            }

            if (first.ToolCalls.Count != 1 || Incomplete(first))
            {
                Console.WriteLine("invalid probe: expected exactly one complete read call.");
                return ToolSupport.None;
            }

            var call = first.ToolCalls[0];
            string? path = null;
            try
            {
                using var args = JsonDocument.Parse(call.Arguments);
                var obj = args.RootElement;
                if (obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().Count() == 1 &&
                    obj.TryGetProperty("path", out var value) && value.ValueKind == JsonValueKind.String)
                    path = value.GetString();
            }
            catch (JsonException)
            {
            }

            var kind = first.ToolCallsFromText ? "as text (parsed)" : "native";
            Console.WriteLine($"{call.Name}({call.Arguments}) {kind}, {sw.Elapsed.TotalSeconds:0.0}s");
            if (call.Name != "read" || !string.Equals(path, "README.md", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("invalid probe: expected read with the single JSON argument path=README.md; no tool result was sent.");
                return ToolSupport.None;
            }

            Console.Write($"[{mode}] sending the synthetic tool result back... ");
            messages.Add(ChatMessage.Assistant(first.Content, first.ToolCalls, first.Reasoning, first.ToolCallsFromText, first.RawContent));
            messages.Add(ChatMessage.Tool(call.Id, call.Name, fakeFile));
            try
            {
                var second = await client.CompleteAsync(new ChatRequest { Messages = messages, Tools = tools, ThinkLess = probeLessThinking }, null, CancellationToken.None);
                bool ok = second.ToolCalls.Count == 0 && !Incomplete(second) && second.Content.Contains(expectedTitle, StringComparison.OrdinalIgnoreCase);
                Console.WriteLine(ok ? "answer uses the synthetic result." : $"unexpected or incomplete answer: \"{Shorten(second.Content, 120)}\"");
                if (!ok) return ToolSupport.None;
            }
            catch (LlmException ex)
            {
                Console.WriteLine($"failed: {ex.Message}");
                return ToolSupport.Failed;
            }

            return first.ToolCallsFromText ? ToolSupport.TextInNative : ToolSupport.Native;
        }

        static bool Incomplete(ChatResponse response) => response.FinishReason is "length" or "content_filter" or RepeatedText.FinishReason;

        static string Shorten(string s, int max)
        {
            s = s.Replace('\n', ' ').Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }
}
