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

        static int Limit(MainViewModel model) => model.Settings!.Llm.MaxOutputTokens;

        static string Said(MainViewModel model) => model.Feed.Items.OfType<NoticeItem>().Last().Text;

        [Fact]
        public async Task The_app_takes_the_limit_from_the_yaml_settings()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.yaml", "llm:\n  baseUrl: http://127.0.0.1:9/v1\n  model: qwen3-8b\n  maxOutputTokens: 6000\nagent:\n  typeMapChars: 0\n");
            // What an older version of the app remembered for this model no longer counts, and goes with the next save.
            repo.Write("desktop.txt", "output=12288 qwen3-8b\nzoom=1.2\n");
            var saved = repo.Path_("desktop.txt");
            var model = new MainViewModel(a => a(), DesktopSettings.Load(saved), saved);
            await model.OpenFolderAsync(repo.Root);
            Assert.Equal(6000, Limit(model));
            Assert.DoesNotContain("output=", File.ReadAllText(saved));

            repo.Write("nexacoder.yaml", "llm:\n  baseUrl: http://127.0.0.1:9/v1\n  model: qwen3-8b\n  maxOutputTokens: 9000\nagent:\n  typeMapChars: 0\n");
            await model.ReloadAsync();
            Assert.Equal(9000, Limit(model));
        }

        [Fact]
        public async Task The_output_command_counts_for_this_run_only()
        {
            using var repo = new TempRepo();
            Configure(repo, ", \"maxOutputTokens\": 6000");
            var saved = repo.Path_("desktop.txt");
            var model = new MainViewModel(a => a(), new DesktopSettings(), saved);
            await model.OpenFolderAsync(repo.Root);

            await model.ExecuteCommandAsync("/output 12k");
            Assert.Equal(12288, Limit(model));
            Assert.StartsWith("Longest reply: 12,288 tokens for this run", Said(model));
            Assert.Contains("llm.maxOutputTokens", Said(model));
            await model.ExecuteCommandAsync("/output default");
            Assert.Equal(6000, Limit(model));
            Assert.Contains("from the settings file", Said(model));

            // A wrong number changes nothing.
            await model.ExecuteCommandAsync("/output lots");
            Assert.Contains("not a number", Said(model));
            await model.ExecuteCommandAsync("/output 40000");
            Assert.Contains("At most 32,768", Said(model));
            Assert.Equal(6000, Limit(model));

            // The list: the default, the usual numbers up to the window, and one's own.
            await model.ExecuteCommandAsync("/output");
            var rows = model.Picker!.Visible.ToList();
            Assert.Equal(new[] { "Default: 6,000", "2,048", "4,096", "8,192", "16,384", "32,768", "Another number..." }, rows.Select(r => r.Title));
            Assert.Equal("current", rows[0].Hint);
            rows[3].Run();
            Assert.Equal(8192, Limit(model));

            // The settings count again once they are read again, and nothing was saved.
            await model.ReloadAsync();
            Assert.Equal(6000, Limit(model));
            Assert.DoesNotContain("8192", File.ReadAllText(saved));
        }

        [Fact]
        public void The_yaml_example_shows_the_limit()
        {
            using var empty = new TempRepo();
            var config = NexaConfig.Load(empty.Root, Path.Combine(RepoRoot(), "nexacoder.example.yaml"));
            Assert.Equal(LlmOptions.DefaultMaxOutputTokens, config.Llm.GivenMaxOutputTokens);
        }

        static string RepoRoot()
        {
            var folder = AppDomain.CurrentDomain.BaseDirectory;
            while (!File.Exists(Path.Combine(folder, "NexaCoder.sln"))) folder = Path.GetDirectoryName(folder)!;
            return folder;
        }
    }
}
