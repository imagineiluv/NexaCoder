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

        [Theory]
        [InlineData("plc_emu_check", "Checking C:\\\\w\\\\emulator.yaml\n[UNLOADER] error: a.workflow: node 'end' is missing\n1 error, 0 warnings.", "[UNLOADER] error: a.workflow: node 'end' is missing")]
        [InlineData("plc_emu_check", "검사 C:\\\\w\\\\emulator.yaml\n[UNLOADER] 오류: a.workflow를 읽지 못했다\n오류 1개, 경고 0개.", "[UNLOADER] 오류: a.workflow를 읽지 못했다")]
        [InlineData("plc_emu_check", "검사 C:\\\\w\\\\emulator.yaml\n오류 0개, 경고 0개.\n종료 코드 0", null)]
        [InlineData("plc_emu_expect", "기대 3개\n실패: 기대 3개 중 1개 통과", "실패: 기대 3개 중 1개 통과")]
        [InlineData("test", "Tests passed: vstest.console (2s). 0 failed, 7 passed, 0 skipped.", null)]
        [InlineData("test", "통과!  - 실패:     0, 통과:   7", null)]
        [InlineData("test", "Tests failed: vstest.console (2s). 1 failed, 6 passed.", "Tests failed: vstest.console (2s). 1 failed, 6 passed.")]
        [InlineData("build", "Build succeeded: MSBuild Shop.sln (3.2s). 0 errors, 0 warnings.", null)]
        [InlineData("run_command", "Exit code 1\nfatal: not a git repository", "fatal: not a git repository")]
        [InlineData("read", "A.cs (lines 1-2 of 2)\n    1| throw new Exception(\"error\");", null)]
        public void The_line_that_says_what_was_wrong(string tool, string output, string? expected) => Assert.Equal(expected, ToolGist.Of(tool, output));

        [Fact]
        public void What_a_check_said_stays_when_its_output_goes()
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 10_000;
            config.Llm.MaxOutputTokens = 1_000;
            var session = new AgentSession();
            session.History.Add(ChatMessage.User("task"));
            void Call(string id, string tool, string arguments, string output)
            {
                session.History.Add(ChatMessage.Assistant("", new[] { new ToolCall(id, tool, arguments) }));
                session.History.Add(ChatMessage.Tool(id, tool, output));
            }

            var filler = string.Concat(Enumerable.Repeat("line\n", 1500));
            Call("c0", "plc_check", "{\"file\":\"a\"}", filler + "error: a is broken");
            Call("c1", "plc_check", "{\"file\":\"b\"}", filler + "error: b is broken");
            for (int i = 2; i < 6; i++) Call("c" + i, "read", "{}", new string('a', 8_000));
            Call("c6", "plc_check", "{\"file\":\"b\"}", "fine now");

            Assert.True(ContextPruner.Prune(session, config, 500, NullAgentObserver.Instance).Freed > 0);
            Assert.Equal(ContextPruner.PrunedMarker + ContextPruner.GistLabel + "error: a is broken", session.History[2].Content);
            Assert.Equal(ContextPruner.PrunedMarker, session.History[4].Content); // checked again since

            // The model that writes the summary is told as well, also of output that is cut short for it.
            var transcript = Compactor.RenderTranscript(session.History, 100_000);
            Assert.Contains("RESULT OF plc_check: (removed earlier to save context; it said: error: a is broken)", transcript);
            Assert.Contains("RESULT OF plc_check: (removed earlier to save context)\n", transcript);
            session.History[2].Pruned = false;
            session.History[2].Content = filler + "error: a is broken";
            Assert.Contains("(it said: error: a is broken)", Compactor.RenderTranscript(session.History, 100));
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
