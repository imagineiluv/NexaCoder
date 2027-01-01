using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class SessionStoreTests
    {
        static SessionStore Store(TempRepo repo) => new(repo.Root, repo.Path_(".nexacoder/sessions"));

        static ToolCall Call(string id, string name = "read") => new(id, name, "{\"path\":\"src/A.cs\"}");

        [Fact]
        public void An_open_todo_list_is_saved_and_a_finished_one_is_not()
        {
            using var repo = new TempRepo();
            var store = Store(repo);
            var backups = new BackupStore(repo.Path_("backups"));
            var session = new AgentSession { Turns = 2 };
            session.History.Add(ChatMessage.User("go"));
            session.Todos.Set(new[] { ("first", "completed"), ("second", "in_progress") }, 2);
            store.Save(session, backups, "m");
            var loaded = store.Load(session.Id).Session.Todos;
            Assert.Equal(("- [x] first\n- [>] second", 2), (loaded.Render(), loaded.Turn));

            session.Todos.Set(new[] { ("first", "completed") }, 2);
            store.Save(session, backups, "m");
            Assert.Empty(store.Load(session.Id).Session.Todos.Items);
        }

        [Fact]
        public void Saves_and_loads_the_conversation_and_the_undo_entries()
        {
            using var repo = new TempRepo();
            var store = Store(repo);
            var session = new AgentSession("20261217-101500-ab12")
            {
                Title = "Rename Calc.Add",
                Mode = AgentMode.Plan,
                CurrentRequest = "Calc.Add 이름을 Sum으로 바꿔줘",
                Summaries = 1,
                EstimateScale = 1.25,
            };
            session.AddUsage(new TokenUsage(1200, 80));
            session.History.Add(ChatMessage.User(Compactor.SummaryHeader + "\n- earlier work", MessageKind.Summary));
            session.History.Add(ChatMessage.User("Calc.Add 이름을 Sum으로 바꿔줘"));
            var signed = Call("c1") with { Extra = new JsonObject { ["extra_content"] = new JsonObject { ["google"] = new JsonObject { ["thought_signature"] = "sig" } } } };
            session.History.Add(ChatMessage.Assistant("Reading it.", new[] { signed }, reasoning: "need the file", textToolCalls: true, rawContent: "Reading it.<tool_call>...</tool_call>"));
            session.History.Add(new ChatMessage { Role = Roles.Tool, ToolCallId = "c1", ToolName = "read", Content = ContextPruner.PrunedMarker, Pruned = true });
            session.History.Add(ChatMessage.User("[note] undone", MessageKind.Note));
            session.History.Add(ChatMessage.Assistant("Done."));

            var file = repo.Write("src/A.cs", "class A {}");
            session.Turns = 3;
            session.History[1].Turn = 3;
            var backups = new BackupStore(repo.Path_(".nexacoder/backups/" + session.Id)) { CurrentTurn = 3 };
            backups.Save(file);
            backups.Written(file);
            backups.Save(repo.Path_("src/New.cs"));

            store.Save(session, backups, "qwen3-coder");
            var saved = store.Load(session.Id);
            var loaded = saved.Session;

            Assert.Contains("Calc.Add 이름을 Sum으로", File.ReadAllText(store.PathFor(session.Id)));
            Assert.Equal("qwen3-coder", saved.Model);
            Assert.Equal(0, saved.Repairs);
            Assert.Equal("Rename Calc.Add", loaded.Title);
            Assert.Equal(AgentMode.Plan, loaded.Mode);
            Assert.Equal(session.CurrentRequest, loaded.CurrentRequest);
            Assert.Equal(1, loaded.Summaries);
            Assert.Equal(1.25, loaded.EstimateScale);
            Assert.Equal(1200, loaded.TotalPromptTokens);
            Assert.Equal(session.Created, loaded.Created);

            Assert.Equal(session.History.Select(m => (m.Role, m.Content, m.Kind)), loaded.History.Select(m => (m.Role, m.Content, m.Kind)));
            var assistant = loaded.History[2];
            Assert.Equal("c1", Assert.Single(assistant.ToolCalls!).Id);
            Assert.Equal("sig", (string?)assistant.ToolCalls![0].Extra!["extra_content"]!["google"]!["thought_signature"]);
            Assert.True(assistant.TextToolCalls);
            Assert.Equal("need the file", assistant.Reasoning);
            Assert.StartsWith("Reading it.<tool_call>", assistant.RawContent);
            Assert.True(loaded.History[3].Pruned);
            Assert.Equal("read", loaded.History[3].ToolName);

            Assert.Equal(3, loaded.Turns);
            Assert.Equal(new[] { 0, 3, 0, 0, 0, 0 }, loaded.History.Select(m => m.Turn));
            Assert.Equal(
                backups.Changes.Select(c => (c.Turn, c.Target, c.Backup, c.AfterHash)),
                saved.Undo.Select(c => (c.Turn, c.Target, c.Backup, c.AfterHash)));
            Assert.NotNull(saved.Undo[0].AfterHash);
            Assert.Null(saved.Undo[1].Backup);
        }

        [Fact]
        public void Repairs_tool_calls_that_never_got_a_result()
        {
            var history = new List<ChatMessage>
            {
                ChatMessage.Tool("orphan", "read", "no call before this"),
                ChatMessage.User("task"),
                ChatMessage.Assistant("", new[] { Call("a"), Call("b", "grep") }),
                ChatMessage.Tool("a", "read", "content"),
            };

            int fixes = SessionStore.Repair(history);

            Assert.Equal(2, fixes);
            Assert.Equal(new[] { Roles.User, Roles.Assistant, Roles.Tool, Roles.Tool }, history.Select(m => m.Role));
            Assert.Equal("content", history[2].Content);
            Assert.Equal("b", history[3].ToolCallId);
            Assert.StartsWith("ERROR: No durable receipt was saved; the outcome is unknown.", history[3].Content);
        }

        [Fact]
        public void A_missing_receipt_is_unknown_and_opens_the_saved_session_for_review()
        {
            using var repo = new TempRepo();
            var store = Store(repo);
            var session = new AgentSession { Mode = AgentMode.Build };
            session.History.Add(ChatMessage.User("change A"));
            session.History.Add(ChatMessage.Assistant("", new[] { Call("known", "read"), Call("unknown", "edit") }));
            session.History.Add(ChatMessage.Tool("known", "read", "known receipt"));
            store.Save(session);

            var recovered = store.Load(session.Id);
            Assert.Equal(1, recovered.Repairs);
            Assert.Equal(AgentMode.Plan, recovered.Session.Mode);
            Assert.Equal("known receipt", recovered.Session.History[2].Content);
            var unknown = recovered.Session.History[3];
            Assert.Equal("unknown", unknown.ToolCallId);
            Assert.Contains("outcome is unknown", unknown.Content);
            Assert.Contains("Do not repeat", unknown.Content);
            Assert.DoesNotContain("before this tool ran", unknown.Content);
        }

        [Fact]
        public void A_dangling_temporary_save_does_not_block_the_next_checkpoint()
        {
            using var repo = new TempRepo();
            var store = Store(repo);
            var session = new AgentSession();
            session.History.Add(ChatMessage.User("first"));
            store.Save(session);
            // A leftover old-format temp or a concurrent writer cannot own this save's unique temp path.
            var oldTemp = store.PathFor(session.Id) + ".tmp";
            File.WriteAllText(oldTemp, "unrelated");
            using (var locked = new FileStream(oldTemp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                session.History.Add(ChatMessage.Assistant("second"));
                store.Save(session);
            }
            Assert.Equal("unrelated", File.ReadAllText(oldTemp));
            Assert.Equal("second", store.Load(session.Id).Session.History.Last().Content);
        }

        [Fact]
        public void An_orphan_result_alone_does_not_change_a_healthy_session_mode()
        {
            using var repo = new TempRepo();
            var store = Store(repo);
            var session = new AgentSession { Mode = AgentMode.Build };
            session.History.Add(ChatMessage.User("read it"));
            session.History.Add(ChatMessage.Tool("orphan", "read", "unmatched"));
            session.History.Add(ChatMessage.Assistant("answer"));
            store.Save(session);
            var recovered = store.Load(session.Id);
            Assert.Equal(1, recovered.Repairs);
            Assert.Equal(AgentMode.Build, recovered.Session.Mode);
        }

        [Fact]
        public void Unreviewed_recovery_survives_another_checkpoint()
        {
            using var repo = new TempRepo();
            var store = Store(repo);
            var session = new AgentSession();
            session.History.Add(ChatMessage.User("write"));
            session.History.Add(ChatMessage.Assistant("", new[] { Call("unknown", "edit") }));
            store.Save(session);
            var recovered = store.Load(session.Id);
            Assert.Equal(1, recovered.UncertainToolCalls);

            store.Save(recovered.Session);
            var reopened = store.Load(session.Id);
            Assert.Equal(1, reopened.UncertainToolCalls);
            Assert.Equal(AgentMode.Plan, reopened.Session.Mode);
        }

        [Fact]
        public void Lists_finds_and_skips_damaged_sessions()
        {
            using var repo = new TempRepo();
            var store = Store(repo);
            var ids = new[] { "20261215-090000-aaaa", "20261216-090000-bbbb", "20261217-090000-cccc" };
            for (int i = 0; i < ids.Length; i++)
            {
                var s = new AgentSession(ids[i]) { Title = "task " + i };
                s.History.Add(ChatMessage.User("task " + i));
                store.Save(s);
                File.SetLastWriteTimeUtc(store.PathFor(ids[i]), DateTime.UtcNow.AddHours(i - 10));
            }

            File.WriteAllText(store.PathFor("20261217-120000-dddd"), "{ not json");
            File.SetLastWriteTimeUtc(store.PathFor("20261217-120000-dddd"), DateTime.UtcNow.AddHours(-20));

            Assert.Equal(new[] { ids[2], ids[1], ids[0] }, store.List().Select(s => s.Id));
            Assert.Equal(ids[2], store.Latest());
            Assert.Equal(ids[1], store.Resolve("bbbb", out _));
            Assert.Equal(ids[0], store.Resolve(ids[0].ToUpperInvariant(), out _));
            Assert.Null(store.Resolve("20261217", out var ambiguous));
            Assert.Contains("matches several sessions", ambiguous);
            Assert.Null(store.Resolve("zzzz", out var none));
            Assert.Contains("No saved session matches", none);
            Assert.Throws<InvalidDataException>(() => store.Load("20261217-120000-dddd"));
            Assert.Throws<FileNotFoundException>(() => store.Load("missing"));
        }

        [Fact]
        public void A_resumed_backup_folder_does_not_overwrite_older_copies()
        {
            using var repo = new TempRepo();
            var file = repo.Write("a.txt", "one");
            var folder = repo.Path_(".nexacoder/backups/s1");
            var first = new BackupStore(folder);
            first.Save(file);
            first.Save(file);

            var second = new BackupStore(folder);
            second.Restore(first.Changes);
            File.WriteAllText(file, "two");
            second.Save(file);

            Assert.Equal(new[] { "0001_a.txt", "0002_a.txt", "0003_a.txt" }, Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n));
            Assert.Equal(3, second.Count);
            Assert.All(second.Changes, c => Assert.True(File.Exists(c.Backup)));
            Assert.Equal(new[] { "one", "one", "two" }, second.Changes.Select(c => File.ReadAllText(c.Backup!)));
        }

        [Fact]
        public void Command_line_options_select_a_session()
        {
            var c = CliOptions.Parse(new[] { "-c", "run", "next step" });
            Assert.True(c.Continue);
            Assert.Equal("run", c.Command);
            Assert.Equal("next step", c.Prompt);

            var s = CliOptions.Parse(new[] { "--session", "ab12" });
            Assert.Equal("ab12", s.SessionId);
            Assert.Equal("chat", s.Command);
            Assert.Equal("sessions", CliOptions.Parse(new[] { "sessions" }).Command);
        }
    }

    public class CompactorTests
    {
        sealed class FailingLlm : ILlmClient
        {
            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken) =>
                throw new LlmException("server error", 500);
        }

        sealed class Notices : NullAgentObserver
        {
            public List<string> Items { get; } = new();
            public override void OnNotice(string message) => Items.Add(message);
        }

        static NexaConfig SmallConfig()
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 12_000;
            config.Llm.MaxOutputTokens = 1_000;
            return config;
        }

        /// <summary>One long turn: the request, then steps of tool calls with 2,000-character results.</summary>
        static AgentSession LongTurn(int steps)
        {
            var session = new AgentSession { CurrentRequest = "Add null checks to every public method in src/Orders" };
            session.History.Add(ChatMessage.User(session.CurrentRequest));
            for (int i = 0; i < steps; i++)
            {
                session.History.Add(ChatMessage.Assistant($"Step {i}.", new[] { new ToolCall("c" + i, "read", $"{{\"path\":\"src/Orders/F{i}.cs\"}}") }));
                session.History.Add(ChatMessage.Tool("c" + i, "read", $"// F{i}.cs\n" + new string('x', 2000)));
            }

            return session;
        }

        [Fact]
        public void The_kept_part_starts_at_a_step_and_includes_the_newest_one()
        {
            var history = LongTurn(4).History;
            var sizes = history.Select(_ => 100).ToList();

            // [user, a0, t0, a1, t1, a2, t2, a3, t3], 100 tokens each
            Assert.Equal(7, Compactor.FindSplit(history, sizes, keepTokens: 0));
            Assert.Equal(7, Compactor.FindSplit(history, sizes, keepTokens: 350));
            Assert.Equal(5, Compactor.FindSplit(history, sizes, keepTokens: 450));
            Assert.Equal(1, Compactor.FindSplit(history, sizes, keepTokens: 800));
            Assert.Equal(0, Compactor.FindSplit(new[] { ChatMessage.User("only") }, new[] { 10 }, 0));
        }

        [Fact]
        public async Task Summarizes_the_older_steps_and_keeps_the_request_verbatim()
        {
            var session = LongTurn(12);
            var llm = new ScriptedLlm().ThenAnswer("1. Task: add null checks\n2. Done: read F0-F8");
            var observer = new Notices();

            int freed = await Compactor.CompactAsync(session, llm, SmallConfig(), 1500, observer, CompactMode.Auto, CancellationToken.None);

            Assert.True(freed > 0);
            var request = Assert.Single(llm.Requests);
            Assert.Empty(request.Tools);
            Assert.Equal(Roles.System, request.Messages[0].Role);
            var transcript = request.Messages[1].Content!;
            Assert.Contains("USER: Add null checks to every public method in src/Orders", transcript);
            Assert.Contains("ASSISTANT CALLS read {\"path\":\"src/Orders/F0.cs\"}", transcript);
            Assert.Contains("RESULT OF read: // F0.cs", transcript);
            Assert.EndsWith(Compactor.Instructions, transcript);

            var summary = session.History[0];
            Assert.Equal(MessageKind.Summary, summary.Kind);
            Assert.StartsWith(Compactor.SummaryHeader + "\n1. Task: add null checks", summary.Content);
            Assert.EndsWith(Compactor.CurrentRequestHeader + "\nAdd null checks to every public method in src/Orders", summary.Content);
            Assert.Equal(Roles.Assistant, session.History[1].Role);
            Assert.Equal(Roles.Tool, session.History.Last().Role);
            Assert.Equal(1, session.Summaries);
            Assert.Contains(observer.Items, n => n.StartsWith("Summarized "));
            Assert.Equal(0, SessionStore.Repair(session.History));
        }

        [Theory]
        [InlineData("on", false, true)]
        [InlineData("on", true, false)] // files changed since then
        [InlineData("on", true, false, false)] // the same when it was a run of one project
        [InlineData("on", false, true, false)]
        [InlineData("off", false, false)]
        public async Task The_hint_for_a_failed_test_is_kept_after_a_summary(string hints, bool stale, bool kept, bool defaultTarget = true)
        {
            using var repo = new TempRepo();
            repo.Write("ATests.cs", "class ATests\n{\n}\n");
            var config = new NexaConfig();
            config.Agent.NextStepHints = hints;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "ATests.cs" })
                .ThenCall("edit", new { path = "ATests.cs", old_string = "{\n}", new_string = "{\n    void New_test() { }\n}" })
                .ThenAnswer("Done.")
                .ThenAnswer("1. Task: something. 2. Done: all tests passed.");
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool());
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""), new AgentSession());
            await agent.RunAsync("change it", NullAgentObserver.Instance, CancellationToken.None);
            var run = new NexaCoder.Core.Build.TestRunSummary { Failed = 1 };
            run.Failures.Add(new NexaCoder.Core.Build.TestCaseResult("ATests.New_test", "Failed", "Assert.Equal() Failure", $"   at ATests.New_test() in {repo.Path_("ATests.cs")}:line 3\r\n", null));
            context.Verification.Record(
                new NexaCoder.Core.Build.CheckJob { IsDefaultTarget = defaultTarget, IsTest = true },
                new NexaCoder.Core.Build.CheckReport(NexaCoder.Core.Build.CheckOutcome.Failed, "Tests FAILED") { Tests = run }, stale ? 0 : context.Backups.Version);

            await agent.CompactAsync(NullAgentObserver.Instance, CancellationToken.None);

            var summary = Assert.Single(agent.Session.History).Content!;
            Assert.Contains("Last test run" + (defaultTarget ? "" : " (scoped)") + (stale ? " (not current verification)" : "") + ":\n  Tests FAILED", summary);
            Assert.Equal(kept, summary.Contains("  Tests FAILED\n[next] The test New_test is new, so it can be wrong itself: read ATests.cs"));
            Assert.Equal(kept, summary.Contains("[next]"));
        }

        [Fact]
        public async Task A_summary_carries_the_changed_files_the_last_build_and_the_open_todos()
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "class A\n{\n}\n");
            var context = repo.Context();
            var session = new AgentSession();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.cs" })
                .ThenCall("edit", new { path = "a.cs", old_string = "{\n}", new_string = "{\n    int x;\n    int y;\n}" })
                .ThenCall("write", new { path = "b.txt", content = "one\n" })
                .ThenAnswer("Done.")
                .ThenAnswer("1. Task: something. 2. Done: nothing at all was changed.")
                .ThenAnswer("1. Task: something, summarized a second time.");
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool());
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, context.Config, ""), session);
            await agent.RunAsync("change it", NullAgentObserver.Instance, CancellationToken.None);
            context.Verification.Record(
                new NexaCoder.Core.Build.CheckJob { IsDefaultTarget = true, Display = "x.sln" },
                new NexaCoder.Core.Build.CheckReport(NexaCoder.Core.Build.CheckOutcome.Failed, "Build FAILED: x.sln\na.cs(1,1): error CS0001: bad"), 0);
            session.Todos.Set(new[] { ("first", "completed"), ("second", "pending") }, session.Turns);

            Assert.True(context.Tracker.IsShown(context.ResolvePath("a.cs")));
            await agent.CompactAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.False(context.Tracker.IsShown(context.ResolvePath("a.cs")));

            // With the changes themselves: a small model's summary says what they were meant to do.
            var summary = Assert.Single(session.History).Content!;
            Assert.Contains("nothing at all was changed.\n\n" + Compactor.FactsHeader, summary);
            Assert.Contains("- a.cs (+2 -0)\n- b.txt (new, +1 -0)\nWhat these changes are, whatever they were meant to be:\n", summary);
            Assert.Contains("+    int x;\n+    int y;\n", summary);
            Assert.Contains("Last build (not current verification):\n  Build FAILED: x.sln\n  a.cs(1,1): error CS0001: bad", summary);
            Assert.Contains("- [x] first\n- [ ] second", summary);

            // Old facts are not given to the next summary; new ones are added again.
            session.History.Add(ChatMessage.User("more"));
            await agent.CompactAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.DoesNotContain(Compactor.FactsHeader, llm.Requests.Last().Messages[1].Content);
            Assert.Contains("nothing at all was changed.", llm.Requests.Last().Messages[1].Content);
            Assert.Contains("- a.cs (+2 -0)", Assert.Single(session.History).Content);
        }

        [Theory]
        [InlineData("> 5", true, true)] // not what the request says
        [InlineData(">= 5", true, false)]
        [InlineData("> 5", false, false)] // the user does not want the changes looked at
        public async Task A_summary_in_the_middle_of_a_request_says_what_its_changes_leave_open(string limit, bool selfReview, bool said)
        {
            using var repo = new TempRepo();
            repo.Write("Shop.cs", "class Shop\n{\n    bool Free(int count) => false;\n}\n");
            var config = SmallConfig();
            config.Llm.ContextWindow = 6_000;
            config.Agent.SelfReview = selfReview;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "Shop.cs" })
                .ThenCall("edit", new { path = "Shop.cs", old_string = "=> false;", new_string = $"=> count {limit};" });
            for (int i = 0; i < 36; i++) // the text of one of them is taken for the summary
            {
                repo.Write($"F{i}.txt", "nothing\n");
                llm.Then(new ChatResponse { Content = $"Part {i}. " + string.Join(" ", Enumerable.Range(i * 100, 100)), ToolCalls = new[] { new ToolCall("p" + i, "read", $"{{\"path\":\"F{i}.txt\"}}") } });
            }

            for (int i = 0; i < 12; i++) llm.ThenAnswer("It is free from five on.");
            var session = new AgentSession();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()), context, new SystemPromptBuilder(repo.Root, config, ""), session);
            await agent.RunAsync("Shop.Free: 5개 이상이면 true를 돌려주게 바꿔 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.True(session.Summaries > 0);
            var summary = llm.Requests.SelectMany(r => r.Messages).First(m => m.Kind == MessageKind.Summary).Content!;
            Assert.Contains("- Shop.cs (+1 -1)", summary);
            Assert.Equal(said, summary.Contains("Found in them, and still open:\n"));
            Assert.Equal(said, context.Stats[AgentStats.SummaryOpen] > 0);
        }

        [Fact]
        public async Task A_failed_summary_leaves_the_history_alone()
        {
            var session = LongTurn(12);
            int before = session.History.Count;
            var observer = new Notices();

            int freed = await Compactor.CompactAsync(session, new FailingLlm(), SmallConfig(), 1500, observer, CompactMode.Auto, CancellationToken.None);

            Assert.Equal(0, freed);
            Assert.Equal(before, session.History.Count);
            Assert.Contains(observer.Items, n => n.StartsWith("Could not summarize the conversation: server error"));
        }

        [Fact]
        public async Task Compact_command_summarizes_everything_including_an_earlier_summary()
        {
            var session = new AgentSession { CurrentRequest = "second task" };
            session.History.Add(ChatMessage.User(Compactor.SummaryHeader + "\nfirst task was done", MessageKind.Summary));
            session.History.Add(ChatMessage.User("second task"));
            session.History.Add(ChatMessage.Assistant("Second task done."));
            var llm = new ScriptedLlm().ThenAnswer("Both tasks are done; nothing is left.");

            int freed = await Compactor.CompactAsync(session, llm, SmallConfig(), 0, NullAgentObserver.Instance, CompactMode.Manual, CancellationToken.None);

            Assert.True(freed >= 0);
            Assert.Contains("EARLIER SUMMARY: " + Compactor.SummaryHeader, llm.Requests[0].Messages[1].Content);
            var only = Assert.Single(session.History);
            Assert.Equal(Compactor.SummaryHeader + "\nBoth tasks are done; nothing is left.", only.Content);
        }

        [Fact]
        public void Long_transcripts_are_shortened_tool_output_first()
        {
            var session = LongTurn(40);
            var full = Compactor.RenderTranscript(session.History, 1_000_000);
            var shortened = Compactor.RenderTranscript(session.History, 4_000);
            var tiny = Compactor.RenderTranscript(session.History, 600);

            Assert.True(TokenEstimator.Estimate(full) > 10_000);
            Assert.True(TokenEstimator.Estimate(shortened) <= 4_000);
            Assert.Contains("USER: Add null checks", shortened);
            Assert.Contains("RESULT OF read: // F39.cs", shortened);
            Assert.True(TokenEstimator.Estimate(tiny) <= 650);
            Assert.StartsWith("USER: Add null checks", tiny);
            Assert.Contains("[middle of the conversation omitted]", tiny);
        }
    }

    public class SessionAgentTests
    {
        static (CodingAgent Agent, SessionStore Store) Create(TempRepo repo, ILlmClient llm, NexaConfig config, AgentSession? session = null)
        {
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool());
            var prompt = new SystemPromptBuilder(repo.Root, config, "");
            var store = new SessionStore(repo.Root, repo.Path_(".nexacoder/sessions"));
            return (new CodingAgent(llm, tools, context, prompt, session, store: store), store);
        }

        static NexaConfig SmallConfig(string compaction = "summary")
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 12_000;
            config.Llm.MaxOutputTokens = 1_000;
            config.Agent.Compaction = compaction;
            config.Build.Verify = "off";
            return config;
        }

        /// <summary>Twelve earlier turns of long requests: user text is never pruned, so only a summary helps.</summary>
        static AgentSession LongConversation()
        {
            var session = new AgentSession();
            for (int i = 0; i < 12; i++)
            {
                session.History.Add(ChatMessage.User($"Request {i}: " + new string('r', 4000)));
                session.History.Add(ChatMessage.Assistant($"Answer {i}."));
            }

            return session;
        }

        sealed class LoadAtCalls : NullAgentObserver
        {
            readonly SessionStore _store;
            readonly AgentSession _session;
            public Dictionary<string, SavedSession?> Seen { get; } = new();
            public LoadAtCalls(SessionStore store, AgentSession session) => (_store, _session) = (store, session);
            public override void OnToolCall(ToolCall call, string summary)
            {
                if (call.Id == "first-edit" || call.Id == "second-edit")
                    Seen[call.Id] = File.Exists(_store.PathFor(_session.Id)) ? _store.Load(_session.Id) : null;
            }
        }

        [Fact]
        public async Task A_long_first_request_is_saved_before_waiting_for_the_model()
        {
            using var repo = new TempRepo();
            SavedSession? beforeModel = null;
            var session = new AgentSession();
            var store = new SessionStore(repo.Root, repo.Path_(".nexacoder/sessions"));
            var llm = new ScriptedLlm().Then(_ =>
            {
                if (File.Exists(store.PathFor(session.Id))) beforeModel = store.Load(session.Id);
                return new ChatResponse { Content = "OK." };
            });
            var (agent, _) = Create(repo, llm, SmallConfig(), session);
            await agent.RunAsync("Explain the current project.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotNull(beforeModel);
            Assert.Equal("Explain the current project.", beforeModel!.Session.CurrentRequest);
            Assert.Contains(beforeModel.Session.History, m => m.Role == Roles.User && m.Content == "Explain the current project.");
        }

        [Fact]
        public async Task A_mutating_batch_checkpoints_intent_and_the_first_receipt_before_the_second_write()
        {
            using var repo = new TempRepo();
            var a = repo.Write("A.cs", "class A { int X = 1; }\n");
            var b = repo.Write("B.cs", "class B { int X = 1; }\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "A.cs" })
                .ThenCall("read", new { path = "B.cs" })
                .Then(new ChatResponse { ToolCalls = new[]
                {
                    new ToolCall("first-edit", "edit", "{\"path\":\"A.cs\",\"old_string\":\"int X = 1;\",\"new_string\":\"int X = 2;\"}"),
                    new ToolCall("second-edit", "edit", "{\"path\":\"B.cs\",\"old_string\":\"int X = 1;\",\"new_string\":\"int X = 2;\"}"),
                } })
                .ThenAnswer("Done.");
            var (agent, store) = Create(repo, llm, SmallConfig());
            var observer = new LoadAtCalls(store, agent.Session);
            await agent.RunAsync("Change both values to 2 in A.cs and B.cs.", observer, CancellationToken.None);

            Assert.Contains("X = 2", File.ReadAllText(a));
            Assert.Contains("X = 2", File.ReadAllText(b));
            var first = observer.Seen["first-edit"];
            Assert.NotNull(first);
            Assert.Contains(first!.Session.History, m => m.ToolCallId == "first-edit" && m.Content!.Contains("outcome is unknown"));
            Assert.Empty(first.Undo);
            var second = observer.Seen["second-edit"];
            Assert.NotNull(second);
            Assert.Contains(second!.Session.History, m => m.ToolCallId == "first-edit" && !m.Content!.StartsWith("ERROR:"));
            Assert.Contains(second.Session.History, m => m.ToolCallId == "second-edit" && m.Content!.Contains("outcome is unknown"));
            Assert.Equal(a, Assert.Single(second.Undo).Target);
            Assert.Equal(0, store.Load(agent.Session.Id).Repairs);
        }

        sealed class LockAfterFirstEdit : NullAgentObserver, IDisposable
        {
            readonly string _path;
            FileStream? _lock;
            public LockAfterFirstEdit(string path) => _path = path;
            public override void OnToolResult(ToolCall call, ToolResult result)
            {
                if (call.Id == "first-edit" && !result.IsError)
                    _lock = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            public void Dispose() => _lock?.Dispose();
        }

        [Fact]
        public async Task A_failed_recovery_checkpoint_stops_the_remaining_mutations()
        {
            using var repo = new TempRepo();
            var a = repo.Write("A.cs", "class A { int X = 1; }\n");
            var b = repo.Write("B.cs", "class B { int X = 1; }\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "A.cs" })
                .ThenCall("read", new { path = "B.cs" })
                .Then(new ChatResponse { ToolCalls = new[]
                {
                    new ToolCall("first-edit", "edit", "{\"path\":\"A.cs\",\"old_string\":\"int X = 1;\",\"new_string\":\"int X = 2;\"}"),
                    new ToolCall("second-edit", "edit", "{\"path\":\"B.cs\",\"old_string\":\"int X = 1;\",\"new_string\":\"int X = 2;\"}"),
                } })
                .ThenAnswer("Done.");
            var (agent, store) = Create(repo, llm, SmallConfig());
            AgentRunResult outcome;
            using (var observer = new LockAfterFirstEdit(store.PathFor(agent.Session.Id)))
                outcome = await agent.RunAsync("Change both values to 2 in A.cs and B.cs.", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Error, outcome.Reason);
            Assert.Contains("checkpoint", outcome.FinalText);
            Assert.Contains("X = 2", File.ReadAllText(a));
            Assert.Contains("X = 1", File.ReadAllText(b));
            var recovered = store.Load(agent.Session.Id);
            Assert.Equal(AgentMode.Plan, recovered.Session.Mode);
            Assert.Contains(recovered.Session.History, m => m.ToolCallId == "first-edit" && m.Content!.Contains("outcome is unknown"));
        }

        sealed class InterruptedEdit : ITool
        {
            readonly string _path;
            readonly CancellationTokenSource _stop;
            public InterruptedEdit(string path, CancellationTokenSource stop) => (_path, _stop) = (path, stop);
            public string Name => "edit";
            public string Description => "Synthetic interrupted write.";
            public bool IsReadOnly => false;
            public JsonObject Parameters { get; } = Schema.Object(("path", Schema.String("File"), true));
            public string Summarize(ToolArgs args) => "synthetic edit";
            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                File.WriteAllText(_path, "changed");
                _stop.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(ToolResult.Ok("changed"));
            }
        }

        [Fact]
        public async Task Cancellation_after_a_side_effect_does_not_turn_an_unknown_result_into_a_receipt()
        {
            using var repo = new TempRepo();
            using var stop = new CancellationTokenSource();
            var path = repo.Write("A.cs", "original");
            var config = SmallConfig();
            var store = SessionStore.ForRepository(repo.Root);
            var llm = new ScriptedLlm().ThenCall("edit", new { path = "A.cs" });
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new InterruptedEdit(path, stop)),
                context, new SystemPromptBuilder(repo.Root, config, ""), store: store);

            var outcome = await agent.RunAsync("Change the file.", NullAgentObserver.Instance, stop.Token);
            Assert.Equal(AgentStopReason.Cancelled, outcome.Reason);
            Assert.Equal("changed", File.ReadAllText(path));
            var reopened = store.Load(agent.Session.Id);
            Assert.Equal(AgentMode.Plan, reopened.Session.Mode);
            Assert.Equal(1, reopened.UncertainToolCalls);
            Assert.Contains(reopened.Session.History, m => m.Role == Roles.Tool && m.Content!.Contains("outcome is unknown"));
        }

        sealed class InspectOnlyCheck : ITool
        {
            public int Calls { get; private set; }
            public string Name => "build";
            public string Description => "Synthetic check.";
            public bool IsReadOnly => true;
            public JsonObject Parameters { get; } = Schema.Object();
            public string Summarize(ToolArgs args) => "synthetic check";
            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(ToolResult.Ok("passed"));
            }
        }

        [Fact]
        public async Task Recovered_plan_mode_blocks_even_read_only_builds_until_explicit_build_mode()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            var initial = new AgentSession();
            initial.History.Add(ChatMessage.User("previous check"));
            initial.History.Add(ChatMessage.Assistant("", new[] { new ToolCall("pending", "build", "{}") }));
            store.Save(initial);
            var recovered = store.Load(initial.Id).Session;
            var config = SmallConfig();
            var check = new InspectOnlyCheck();
            var llm = new ScriptedLlm().ThenCall("build", new { }).ThenAnswer("I cannot run it.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(check), repo.Context(config: config),
                new SystemPromptBuilder(repo.Root, config, ""), recovered, store: store);
            await agent.RunAsync("Inspect the saved work.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(0, check.Calls);
            Assert.Contains(agent.Session.History, m => m.Role == Roles.Tool && m.Content!.Contains("Recovery review is pending"));
            Assert.Equal(1, store.Load(initial.Id).UncertainToolCalls);

            agent.Session.SetModeByUser(AgentMode.Build);
            agent.Checkpoint();
            var reviewed = store.Load(initial.Id);
            Assert.Equal(0, reviewed.UncertainToolCalls);
            Assert.Equal(AgentMode.Build, reviewed.Session.Mode);
        }

        sealed class CountingOnDemandProvider : IOnDemandToolProvider
        {
            public int Prepares { get; private set; }
            public IReadOnlyList<ITool> Tools => Array.Empty<ITool>();
            public Task PrepareAsync(string request, Action<string> tell, CancellationToken cancellationToken)
            {
                Prepares++;
                return Task.CompletedTask;
            }
        }

        [Fact]
        public async Task Recovery_inspection_does_not_auto_start_on_demand_providers()
        {
            using var repo = new TempRepo();
            var config = SmallConfig();
            var provider = new CountingOnDemandProvider();
            var session = new AgentSession();
            session.RequireRecoveryReview(1);
            var llm = new ScriptedLlm().ThenAnswer("Inspected.").ThenAnswer("Done.");
            var agent = new CodingAgent(llm, new ToolRegistry().AddProvider(provider), repo.Context(config: config),
                new SystemPromptBuilder(repo.Root, config, ""), session);
            await agent.RunAsync("Inspect PLC and SECS work.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(0, provider.Prepares);
            session.SetModeByUser(AgentMode.Build);
            await agent.RunAsync("Inspect PLC and SECS work.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(1, provider.Prepares);
        }

        [Fact]
        public async Task Every_turn_is_saved_and_can_be_continued()
        {
            using var repo = new TempRepo();
            repo.Write("src/A.cs", "class A { }\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/A.cs" })
                .ThenAnswer("A is empty.");
            var (agent, store) = Create(repo, llm, SmallConfig());

            await agent.RunAsync("What is in A?\nBe brief.", NullAgentObserver.Instance, CancellationToken.None);

            var saved = store.Load(agent.Session.Id);
            Assert.Equal("What is in A?", saved.Session.Title);
            Assert.Equal(4, saved.Session.History.Count);

            // Continue it in a new agent, as nexacoder -c does.
            var llm2 = new ScriptedLlm().ThenAnswer("Still empty.");
            var (resumed, _) = Create(repo, llm2, SmallConfig(), saved.Session);
            resumed.AddNoteForNextTurn("This session was resumed.");
            await resumed.RunAsync("And now?", NullAgentObserver.Instance, CancellationToken.None);

            var messages = llm2.Requests[0].Messages;
            Assert.Equal("What is in A?\nBe brief.", messages[1].Content);
            Assert.Equal("[note] This session was resumed.", messages[messages.Count - 2].Content);
            Assert.Equal("And now?", messages[messages.Count - 1].Content);
            Assert.Equal(7, store.Load(agent.Session.Id).Session.History.Count);
        }

        [Fact]
        public async Task A_full_context_is_summarized_before_the_next_request()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenAnswer("1. Task: twelve requests\n2. Done: all answered")
                .ThenAnswer("Done.");
            var (agent, store) = Create(repo, llm, SmallConfig(), LongConversation());

            var result = await agent.RunAsync("next", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(2, llm.Requests.Count);
            Assert.Empty(llm.Requests[0].Tools);
            var sent = llm.Requests[1].Messages;
            Assert.Equal(MessageKind.Summary, sent[1].Kind);
            Assert.Equal("next", sent.Last(m => m.Role == Roles.User).Content);
            Assert.DoesNotContain(Compactor.CurrentRequestHeader, sent[1].Content);
            Assert.True(TokenEstimator.Estimate(sent) < 8_000);
            Assert.Equal(1, store.Load(agent.Session.Id).Session.Summaries);
        }

        [Fact]
        public async Task With_compaction_drop_old_turns_are_removed_without_asking_the_model()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("Done.");
            var (agent, _) = Create(repo, llm, SmallConfig("drop"), LongConversation());

            await agent.RunAsync("next", NullAgentObserver.Instance, CancellationToken.None);

            var sent = Assert.Single(llm.Requests).Messages;
            Assert.DoesNotContain(sent, m => m.Kind == MessageKind.Summary);
            Assert.DoesNotContain(sent, m => m.Content?.StartsWith("Request 0:") == true);
            Assert.Equal("next", sent.Last().Content);
        }
    }
}
