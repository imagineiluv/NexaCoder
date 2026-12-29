using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Tools;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.ViewModels;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The longest reply (llm.maxOutputTokens): its default, what is kept free for it, and typing one.</summary>
    public class OutputLimitTests
    {
        [Theory]
        [InlineData("8192", 8192)]
        [InlineData(" 8,192 ", 8192)]
        [InlineData("16k", 16384)]
        [InlineData("16 K", 16384)]
        [InlineData("32768", 32768)]
        [InlineData("256", 256)]
        [InlineData("", null)]
        [InlineData("default", null)]
        [InlineData("Auto", null)]
        public void A_typed_limit_is_read(string text, int? expected)
        {
            Assert.True(OutputLimit.TryRead(text, 32768, out var tokens, out var error));
            Assert.Equal(expected, tokens);
            Assert.Equal("", error);
        }

        [Theory]
        [InlineData("many", "not a number")]
        [InlineData("-5", "not a number")]
        [InlineData("1.5k", "not a number")]
        [InlineData("k", "not a number")]
        [InlineData("32769", "At most 32,768")]
        [InlineData("33k", "At most 32,768")]
        [InlineData("9000000000000000000", "At most 32,768")]
        [InlineData("9000000000000000k", "At most 32,768")]
        [InlineData("255", "At least 256")]
        [InlineData("0", "At least 256")]
        public void A_limit_that_makes_no_sense_is_refused_with_the_reason(string text, string reason)
        {
            Assert.False(OutputLimit.TryRead(text, 32768, out var tokens, out var error));
            Assert.Null(tokens);
            Assert.Contains(reason, error);
        }

        [Fact]
        public void The_default_is_25000_and_leaves_the_conversation_its_room()
        {
            Assert.Equal(25000, new LlmOptions().MaxOutputTokens);
            Assert.Null(new LlmOptions().GivenMaxOutputTokens);
            Assert.Equal(25000, new LlmOptions { Model = "qwen3-8b" }.Clone().MaxOutputTokens);
            Assert.Equal(16384, new LlmOptions { MaxOutputTokens = 16384 }.Clone().GivenMaxOutputTokens);

            // What the conversation leaves free: as before 25,000 was the default in a small window, a quarter of a large one.
            Assert.Equal(4096, new LlmOptions { Model = "qwen3-coder" }.ReservedOutputTokens);
            Assert.Equal(8192, new LlmOptions { Model = "gpt-oss-20b" }.ReservedOutputTokens);
            Assert.Equal(4096, new LlmOptions { Model = "qwen3-8b", ContextWindow = 16384 }.ReservedOutputTokens);
            Assert.Equal(16384, new LlmOptions { ContextWindow = 65536 }.ReservedOutputTokens);
            Assert.Equal(25000, new LlmOptions { ContextWindow = 128000 }.ReservedOutputTokens);
            Assert.Equal(1536, new LlmOptions { ContextWindow = 7900, MaxOutputTokens = 1536 }.ReservedOutputTokens);
            Assert.Equal(0, new LlmOptions { MaxOutputTokens = 0 }.ReservedOutputTokens);
            Assert.Equal(32768 - 4096 - 5000, ContextPruner.Budget(new NexaConfig(), 5000));
        }

        static CodingAgent Agent(TempRepo repo, ILlmClient llm, NexaConfig config)
        {
            var context = repo.Context(config: config);
            return new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""));
        }

        [Fact]
        public async Task A_reply_may_be_as_long_as_the_window_has_room_for()
        {
            using var repo = new TempRepo();
            async Task<int?> Sent(int window, string request, int? limit = null)
            {
                var config = new NexaConfig();
                config.Llm.ContextWindow = window;
                config.Llm.GivenMaxOutputTokens = limit;
                var llm = new ScriptedLlm().ThenAnswer("Done.");
                await Agent(repo, llm, config).RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);
                return llm.Requests[0].MaxTokens;
            }

            // Null: what is kept free anyway (LlmOptions.ReservedOutputTokens), which the client sends then.
            Assert.Null(await Sent(128000, "hello"));
            Assert.InRange((await Sent(32768, "hello"))!.Value, 20000, 25000);
            Assert.InRange((await Sent(32768, new string('x', 32000)))!.Value, 8000, 20000);
            Assert.InRange((await Sent(8192, "hello"))!.Value, 4097, 8192 - 512);
            Assert.InRange((await Sent(8192, new string('x', 4 * 2600))) ?? 4096, 4096, 4096);
            Assert.Null(await Sent(32768, "hello", limit: 2000));
            Assert.Equal(12000, await Sent(32768, "hello", limit: 12000));
        }

        [Fact]
        public async Task A_server_without_room_for_a_long_reply_is_asked_for_a_shorter_one()
        {
            using var repo = new TempRepo();
            var requests = new System.Collections.Generic.List<int?>();
            var llm = new RefusingLlm(request =>
            {
                requests.Add(request.MaxTokens);
                if (request.MaxTokens is > 8192) throw new LlmException("This model's maximum context length is 16384 tokens. However, you requested 24000 tokens.", statusCode: 400);
                return new ChatResponse { Content = "Done." };
            });
            var agent = Agent(repo, llm, new NexaConfig());

            var result = await agent.RunAsync("hello", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(2, requests.Count);
            Assert.True(requests[0] > 8192);
            Assert.Null(requests[1]);

            // The next request does not try again.
            await agent.RunAsync("and again", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(3, requests.Count);
            Assert.Null(requests[2]);
        }

        sealed class RefusingLlm : ILlmClient
        {
            readonly Func<ChatRequest, ChatResponse> _answer;

            public RefusingLlm(Func<ChatRequest, ChatResponse> answer) => _answer = answer;

            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken) => Task.FromResult(_answer(request));
        }

        // ---- the desktop app ------------------------------------------------------------------

        /// <summary>Port 9 answers nothing: the app says so, and everything here works without a server.</summary>
        static void Configure(TempRepo repo, string more = "") =>
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"http://127.0.0.1:9/v1\", \"model\": \"qwen3-8b\"" + more + " }, \"agent\": { \"typeMapChars\": 0 } }");

        [Fact]
        public async Task A_limit_typed_in_the_app_is_kept_for_its_model()
        {
            using var repo = new TempRepo();
            Configure(repo);
            var saved = repo.Path_("desktop.txt");
            var model = new MainViewModel(a => a(), new DesktopSettings(), saved);
            Assert.Equal("", model.OutputLimitText);
            Assert.False(model.SetOutputLimit("8192"));
            await model.OpenFolderAsync(repo.Root);
            Assert.Equal("25,000", model.OutputLimitText);
            Assert.Equal("default", model.OutputLimitHint);
            Assert.False(model.HasOwnOutputLimit);

            // Leaving the box as it is keeps no number.
            model.OutputLimitText = "25,000";
            Assert.False(model.HasOwnOutputLimit);

            model.OutputLimitText = "12k";
            Assert.Equal("12,288", model.OutputLimitText);
            Assert.True(model.HasOwnOutputLimit);
            Assert.Contains("25,000", model.OutputLimitHint);

            // Another model has its own; /reload and the next start keep them.
            model.UseModel("qwen3-coder");
            Assert.Equal("25,000", model.OutputLimitText);
            await model.ExecuteCommandAsync("/output 4096");
            Assert.Equal("4,096", model.OutputLimitText);
            Assert.StartsWith("Longest reply: 4,096 tokens for qwen3-coder", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            await model.ReloadAsync();
            Assert.Equal("12,288", model.OutputLimitText);
            var next = DesktopSettings.Load(saved);
            Assert.Equal(12288, next.OutputLimits["QWEN3-8B"]);
            Assert.Equal(4096, next.OutputLimits["qwen3-coder"]);

            // Emptied: the default again.
            model.OutputLimitText = "";
            Assert.Equal("25,000", model.OutputLimitText);
            Assert.False(DesktopSettings.Load(saved).OutputLimits.ContainsKey("qwen3-8b"));
        }

        [Fact]
        public async Task A_wrong_number_stays_in_the_box_and_changes_nothing()
        {
            using var repo = new TempRepo();
            Configure(repo, ", \"maxOutputTokens\": 6000");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.txt"));
            await model.OpenFolderAsync(repo.Root);
            Assert.Equal("6,000", model.OutputLimitText);
            Assert.Equal("from the settings file", model.OutputLimitHint);

            model.OutputLimitText = "40000";
            Assert.Equal("40000", model.OutputLimitText);
            Assert.Contains("At most 32,768", model.OutputLimitError);
            Assert.Equal("", model.OutputLimitHint);
            Assert.False(model.HasOwnOutputLimit);
            model.ForgetWrongOutputLimit();
            Assert.Equal("6,000", model.OutputLimitText);
            Assert.Equal("", model.OutputLimitError);

            // Typed as a command it is said in the conversation, and the box keeps the limit in use.
            await model.ExecuteCommandAsync("/output lots");
            Assert.Contains("not a number", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            Assert.Equal("6,000", model.OutputLimitText);

            // The list: the default, the usual numbers up to the window, and one's own.
            await model.ExecuteCommandAsync("/output");
            var rows = model.Picker!.Visible.ToList();
            Assert.Equal(new[] { "Default: 6,000", "2,048", "4,096", "8,192", "16,384", "32,768", "Another number..." }, rows.Select(r => r.Title));
            Assert.Equal("current", rows[0].Hint);
            rows[3].Run();
            Assert.Equal("8,192", model.OutputLimitText);
            await model.ExecuteCommandAsync("/output default");
            Assert.Equal("6,000", model.OutputLimitText);
        }
    }
}
