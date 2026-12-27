using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Reads of files that were edited later leave the context first, and earlier than other output.</summary>
    public class PruneTests
    {
        static NexaConfig Config()
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 12_000;
            config.Llm.MaxOutputTokens = 2_000;
            return config; // 10,000 tokens for the conversation
        }

        static ChatMessage Tool(string name, string content) => ChatMessage.Tool("c", name, content);

        static string Read(string path, int tokens) => $"{path} (lines 1-90 of 90)\n" + string.Concat(Enumerable.Repeat("word ", tokens));

        static AgentSession Session(params ChatMessage[] messages)
        {
            var session = new AgentSession();
            session.History.Add(ChatMessage.User("go"));
            session.History.AddRange(messages);
            session.History.Add(Tool("grep", string.Concat(Enumerable.Repeat("tail ", 3000))));
            for (int i = 0; i < 4; i++) session.History.Add(ChatMessage.Assistant("ok"));
            return session;
        }

        static int Tokens(AgentSession session) => TokenEstimator.Estimate(session.History);

        [Fact]
        public void History_budget_never_invents_room_outside_the_context_window()
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 4096;
            config.Llm.MaxOutputTokens = 2048;
            Assert.Equal(548, ContextPruner.Budget(config, 1500));
            Assert.Equal(0, ContextPruner.Budget(config, 3000));
        }

        [Fact]
        public void Reasoning_tokens_are_counted_conservatively()
        {
            var message = ChatMessage.Assistant("OK");
            var before = TokenEstimator.Estimate(message);
            message.Reasoning = new string('a', 4000);
            Assert.True(TokenEstimator.Estimate(message) >= before + 1000);
        }

        [Fact]
        public async Task Small_model_caps_the_actual_output_request_to_remaining_context()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Agent.Profile = "small";
            config.Llm.ContextWindow = 4096;
            config.Llm.MaxOutputTokens = 4096;
            config.Build.Verify = "off";
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenAnswer("OK");
            var agent = new CodingAgent(llm, new NexaCoder.Core.Tools.ToolRegistry(), context, new SystemPromptBuilder(repo.Root, config, ""));
            await agent.RunAsync("Explain the repository briefly.", NullAgentObserver.Instance, System.Threading.CancellationToken.None);
            var sent = Assert.Single(llm.Requests);
            Assert.NotNull(sent.MaxTokens);
            Assert.InRange(sent.MaxTokens!.Value, 1, 4095);
            Assert.True(TokenEstimator.Estimate(sent.Messages) + TokenEstimator.Estimate(sent.Tools) + sent.MaxTokens.Value <= 4096);
        }

        [Fact]
        public void In_a_small_window_two_files_stay_together()
        {
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Llm.ContextWindow = 5_500;
            config.Llm.MaxOutputTokens = 1_500; // 4,000 tokens for the conversation
            var session = new AgentSession();
            session.History.Add(ChatMessage.User(string.Concat(Enumerable.Repeat("note ", 500))));
            foreach (var path in new[] { "src/A.cs", "src/B.cs" })
            {
                session.History.Add(ChatMessage.Assistant("", new[] { new ToolCall("c", "read", "{}") }));
                session.History.Add(Tool("read", Read(path, 900)));
            }

            Assert.InRange(Tokens(session), 2_000, 3_400);
            Assert.Equal(0, ContextPruner.Prune(session, config, 0, NullAgentObserver.Instance).Freed);

            // A third one pushes out the oldest, not both.
            session.History.Add(ChatMessage.Assistant("", new[] { new ToolCall("c", "read", "{}") }));
            session.History.Add(Tool("read", Read("src/C.cs", 900)));
            Assert.True(ContextPruner.Prune(session, config, 0, NullAgentObserver.Instance).Freed > 0);
            Assert.Equal(new[] { true, false, false }, session.History.Where(m => m.Role == Roles.Tool).Select(m => m.Pruned));

            Assert.Equal((0.5, 0.5), ContextPruner.Shares(config, 20_000));
            config.Agent.PruneThreshold = 0.6;
            Assert.Equal((0.6, 0.5), ContextPruner.Shares(config, 4_000));
        }

        [Fact]
        public void Outdated_reads_go_at_half_of_the_budget()
        {
            var session = Session(
                Tool("read", Read("src/A.cs", 1500)),
                Tool("read_file", Read("src/B.cs", 1500)),
                Tool("edit", "Edited src/A.cs (+1 -1 lines)."));
            Assert.InRange(Tokens(session), 5_000, 8_000);

            var result = ContextPruner.Prune(session, Config(), 0, NullAgentObserver.Instance);

            Assert.True(result.Freed > 500);
            Assert.Equal(ContextPruner.OutdatedMarker("src/A.cs"), session.History[1].Content);
            Assert.True(session.History[1].Pruned);
            Assert.StartsWith("src/B.cs (lines", session.History[2].Content);
        }

        [Fact]
        public void A_read_after_the_edit_and_a_failed_edit_change_nothing()
        {
            var session = Session(
                Tool("edit", "Edited src/A.cs (+1 -1 lines)."),
                Tool("read", Read("src/A.cs", 1500)),
                Tool("read", Read("src/B.cs", 1500)),
                Tool("edit", "ERROR: old_string was not found in the file."));

            Assert.Equal(0, ContextPruner.Prune(session, Config(), 0, NullAgentObserver.Instance).Freed);
        }

        [Fact]
        public void Little_is_left_alone_and_so_is_a_short_history()
        {
            var little = Session(Tool("read", Read("src/A.cs", 100)), Tool("read", Read("src/B.cs", 2500)), Tool("write", "Edited src/A.cs (+1 -1 lines; whole file)."));
            Assert.True(Tokens(little) > 5_000);
            Assert.Equal(0, ContextPruner.Prune(little, Config(), 0, NullAgentObserver.Instance).Freed);

            var roomy = Config();
            roomy.Llm.ContextWindow = 40_000;
            var session = Session(Tool("read", Read("src/A.cs", 3000)), Tool("edit", "Edited src/A.cs (+1 -1 lines)."));
            Assert.Equal(0, ContextPruner.Prune(session, roomy, 0, NullAgentObserver.Instance).Freed);
        }

        [Fact]
        public async Task The_real_tools_write_the_headers_it_looks_for()
        {
            using var repo = new TempRepo();
            repo.Write("src/A b.cs", "class A\n{\n    int x;\n    int y;\n}\n" + string.Concat(Enumerable.Repeat("// more\n", 20)));
            var context = repo.Context();
            var read = await new ReadTool().Run(context, new { path = "src/A b.cs" });
            var edit = await new EditTool().Run(context, new { path = "src/A b.cs", old_string = "int x;", new_string = "int z;" });
            var created = await new WriteTool().Run(context, new { path = "New.cs", content = string.Concat(Enumerable.Repeat("// more\n", 20)) });
            var history = new[] { Tool("read", read.Output), Tool("read", "New.cs (lines 1-20 of 20)\n" + new string('x', 300)), Tool("edit", edit.Output), Tool("write", created.Output) };

            Assert.Equal(new[] { (0, "src/A b.cs"), (1, "New.cs") }, ContextPruner.OutdatedReads(history, history.Length));
        }
    }
}
