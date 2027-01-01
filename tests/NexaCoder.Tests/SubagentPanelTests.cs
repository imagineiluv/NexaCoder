using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.ViewModels;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Subagents for the user: /agent, the question where work is done, and watching, stopping and asking one more.</summary>
    public class SubagentPanelTests
    {
        const string Question = "주문 취소가 전체 코드에서 어디로 이어지는지 분석해줘";

        sealed class Chooser : ISubagentChooser
        {
            readonly SubagentChoice _choice;

            public Chooser(bool subagent, bool always = false) => _choice = new SubagentChoice(subagent, always);

            public List<SubagentOffer> Offers { get; } = new();

            public Task<SubagentChoice> ChooseAsync(SubagentOffer offer, CancellationToken cancellationToken)
            {
                Offers.Add(offer);
                return Task.FromResult(_choice);
            }
        }

        /// <summary>Everything a front end is told, in order.</summary>
        sealed class Recorder : NullAgentObserver
        {
            public List<string> Lines { get; } = new();

            public override void OnTextDelta(string text) => Lines.Add("text: " + text);
            public override void OnToolCall(ToolCall call, string summary) => Lines.Add("call: " + summary);
            public override void OnToolResult(ToolCall call, ToolResult result) => Lines.Add("result: " + result.Output.Split('\n')[0]);
            public override void OnNotice(string message) => Lines.Add("notice: " + message);
        }

        sealed class Session
        {
            public Session(TempRepo repo, ILlmClient llm, Chooser? chooser = null, Action<NexaConfig>? set = null, bool autoApprove = false, SavedApprovals? saved = null)
            {
                var config = new NexaConfig();
                config.Agent.SelfReview = false;
                config.Build.Verify = "off";
                config.Llm.ContextWindow = 12_000;
                config.Llm.MaxOutputTokens = 500;
                set?.Invoke(config);
                Context = new ToolContext
                {
                    Root = repo.Root,
                    Config = config,
                    Permissions = new PermissionEngine(config.Permissions, null, autoApprove, config.DefaultPermissions) { Saved = saved },
                    Tracker = new NexaCoder.Core.Files.FileTracker(),
                    Backups = new NexaCoder.Core.Files.BackupStore(Path.Combine(repo.Root, ".nexacoder", "backups", "test")),
                    Walker = new NexaCoder.Core.Files.FileWalker(repo.Root),
                };
                var session = new AgentSession();
                var tools = StandardTools.Create();
                var builder = new SystemPromptBuilder(repo.Root, config, "");
                var runner = new SubagentRunner(llm, tools, builder, session);
                Places = new WorkPlaces(config, Context.Permissions, chooser);
                if (config.Agent.Subagent.Enabled) tools.Add(new SubagentTool(runner, session, config, Places));
                Agent = new CodingAgent(llm, tools, Context, builder, session);
                Host = new SubagentHost(Agent, runner, Places);
                Runner = runner;
            }

            public SubagentRunner Runner { get; }

            public ToolContext Context { get; }
            public CodingAgent Agent { get; }
            public WorkPlaces Places { get; }
            public SubagentHost Host { get; }

            public IReadOnlyList<ChatMessage> History => Agent.Session.History;

            /// <summary>An answer long enough to fill more than a quarter of the context.</summary>
            public Session Talked()
            {
                Agent.AddTurn("What does the shop do?", () => string.Join(" ", Enumerable.Repeat("It takes orders and sends them.", 450)));
                return this;
            }
        }

        [Theory]
        [InlineData(Question, true)]
        [InlineData("이 프로젝트의 전체 구조를 설명해줘", true)]
        [InlineData("OrderService.Submit을 호출하는 곳을 모두 찾아줘", true)]
        [InlineData("Where is Customer.Grade changed and who calls that code?", true)]
        [InlineData("trace how an order flows through this solution", true)]
        [InlineData("그건 어디서 호출해?", false)]
        [InlineData("이 클래스는 어디서 쓰는지 알려줘", false)]
        [InlineData("방금 말한 흐름을 다시 설명해줘", false)]
        [InlineData("why did you change all of those files?", false)]
        [InlineData("모든 메서드에 null 검사를 추가해줘", false)]
        [InlineData("fix the total and find all callers", false)]
        [InlineData("고마워", false)]
        public void Only_a_wide_question_that_stands_alone_is_offered(string request, bool wide) => Assert.Equal(wide, RuleClassifier.TakesManyFiles(request));

        [Fact]
        public async Task Asked_more_a_subagent_goes_on_from_the_code_it_read()
        {
            using var repo = new TempRepo();
            repo.Write("src/Orders.cs", "namespace Shop\n{\n    public class Orders\n    {\n        public void Place(string id) => Store(id);\n        void Store(string id) { }\n    }\n}\n");
            repo.Write("src/Billing.cs", "namespace Shop\n{\n    public class Billing\n    {\n        public void Charge(int amount) => Book(amount);\n        void Book(int amount) { }\n    }\n}\n");
            var llm = new ScriptedLlm()
                .ThenAnswer("`Orders.Place`는 `Store`를 부릅니다(src/Orders.cs:5).")
                .ThenAnswer("`Store`는 하는 일이 없습니다(src/Orders.cs:6).")
                .ThenAnswer("`Billing.Charge`는 `Book`을 부릅니다(src/Billing.cs:5).");
            var session = new Session(repo, llm);
            session.Runner.Prepare = (child, context, run) => NexaCoder.Tools.Hosting.AppHost.Equip(child, context, new NexaCoder.Tools.CSharp.SymbolIndex(), new NexaCoder.Tools.CSharp.SemanticWorkspace(), run);
            int Followed() => llm.Requests.Last().Messages.Count(m => m.Content?.StartsWith("[note] How the code this request names is connected", StringComparison.Ordinal) == true);

            var first = await session.Host.StartAsync(SubagentKind.Explore, "Orders.Place가 어떻게 동작하는지 설명해 줘", new Recorder(), CancellationToken.None);
            Assert.Equal(1, Followed());
            await session.Host.AskAsync(first.Run!, "그 안의 Store()는 어떻게 동작해?", new Recorder(), CancellationToken.None);
            Assert.Equal(1, Followed()); // the code is in its conversation
            var last = await session.Host.AskAsync(first.Run!, "Billing.Charge는 어떻게 동작하는지 설명해 줘", new Recorder(), CancellationToken.None);
            Assert.Equal(2, Followed()); // that is new
            Assert.Contains("Billing.Charge", last.Result.FinalText);
            Assert.Equal(3, llm.Requests.Count);
        }

        [Theory]
        [InlineData("timeoutSeconds를 0으로 두면 어떻게 돼?", true)]
        [InlineData("그럼 최대는 얼마야?", true)]
        [InlineData("What does Limits do with it?", true)]
        [InlineData("Limits.cs의 다른 메서드도 설명해 줘", true)]
        [InlineData("Billing.Charge는 어떻게 동작해?", false)]
        [InlineData("What about Billing.cs?", false)]
        [InlineData("OnlyAsked는 어디에 있어?", false)]
        public void A_question_goes_on_from_what_was_told_before(string question, bool told)
        {
            var history = new[]
            {
                ChatMessage.User("OnlyAsked와 Limits를 설명해 줘"),
                ChatMessage.User("[note] src/Limits.cs (lines 1-9 of 9)\n   3| class Limits { int? TimeoutSeconds; }", MessageKind.Note),
                ChatMessage.Assistant("`Limits`는 시간 한도를 정합니다."),
            };
            Assert.Equal(told, NexaCoder.Tools.CSharp.RequestLocator.IsSpokenOf(question, history));
        }

        [Fact]
        public void An_offer_needs_a_conversation_that_is_a_quarter_full()
        {
            using var repo = new TempRepo();
            var session = new Session(repo, new ScriptedLlm(), new Chooser(true));
            Assert.Null(session.Host.Offer(Question));
            session.Talked();
            var offer = session.Host.Offer(Question)!;
            Assert.Equal((SubagentKind.Explore, Question, false), (offer.Kind, offer.Task, offer.ByModel));
            Assert.Matches("already fills [3-9][0-9]% of the context", offer.Reason);
            Assert.Null(session.Host.Offer(Question + " @a.txt")); // the file goes with the request
            session.Context.Config.Agent.Subagent.Offer = "here";
            Assert.Null(session.Host.Offer(Question));
        }

        [Fact]
        public async Task The_user_chooses_a_subagent_and_only_its_report_comes_back()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "secret of the file\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" }, "Looking.")
                .ThenAnswer("It ends in a.txt:1.")
                .ThenAnswer("As the subagent said.");
            var chooser = new Chooser(subagent: true);
            var session = new Session(repo, llm, chooser).Talked();
            var shown = new Recorder();
            var own = new Recorder();
            session.Host.Runs.Watch = _ => own;

            var done = await session.Host.RunAsync(Question, shown, CancellationToken.None);

            Assert.Equal((AgentStopReason.Completed, "It ends in a.txt:1.", 2), (done.Result.Reason, done.Result.FinalText, done.Result.Steps));
            Assert.Equal((1, SubagentState.Done, true, 2), (done.Run!.Number, done.Run.State, done.Run.ByUser, done.Run.Steps));
            Assert.Equal(new[]
            {
                "call: subagent explore: " + Question,
                "notice: [subagent explore] read a.txt",
                "result: [subagent explore: 2 steps]",
                "text: It ends in a.txt:1.",
            }, shown.Lines);
            Assert.Equal(new[] { "text: Looking.", "call: read a.txt" }, own.Lines.Take(2));
            Assert.Equal("text: It ends in a.txt:1.", own.Lines.Last());
            Assert.Single(chooser.Offers);

            // The conversation got the question and the report, and the model goes on from them.
            Assert.Equal(new[] { Question, "[from subagent 1, explore]\nIt ends in a.txt:1." }, session.History.Skip(session.History.Count - 2).Select(m => m.Content));
            Assert.DoesNotContain(session.History, m => (m.Content ?? "").Contains("secret of the file"));
            Assert.Contains("[For context only, the conversation before your task]\nThe user asked: What does the shop do?", llm.Requests[0].Messages.Last().Content);
            Assert.EndsWith("[Your task]\n" + Question, llm.Requests[0].Messages.Last().Content);
            await session.Host.RunAsync("고마워", shown, CancellationToken.None);
            Assert.Contains(llm.Requests[2].Messages, m => m.Content == "[from subagent 1, explore]\nIt ends in a.txt:1.");
        }

        [Fact]
        public async Task Pending_recovery_keeps_a_wide_inspection_in_the_parent_conversation()
        {
            using var repo = new TempRepo();
            var chooser = new Chooser(subagent: true);
            var llm = new ScriptedLlm().ThenAnswer("Inspected here.");
            var session = new Session(repo, llm, chooser).Talked();
            session.Agent.Session.RequireRecoveryReview(1);
            var result = await session.Host.RunAsync(Question, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Null(result.Run);
            Assert.Empty(chooser.Offers);
            Assert.Empty(session.Host.Runs.All);
            Assert.Equal("Inspected here.", result.Result.FinalText);
            Assert.Equal(1, session.Agent.Session.RecoveryPendingCount);
        }

        [Theory]
        [InlineData("explore")]
        [InlineData("review")]
        [InlineData("edit")]
        public async Task Pending_recovery_blocks_every_explicit_subagent_kind(string role)
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("Should not run.");
            var session = new Session(repo, llm);
            session.Agent.Session.RequireRecoveryReview(1);
            var kind = role == "edit" ? SubagentKind.Edit : role == "review" ? SubagentKind.Review : SubagentKind.Explore;
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.Host.StartAsync(kind, "Inspect this workspace.", NullAgentObserver.Instance, CancellationToken.None));
            Assert.Contains("Recovery review", denied.Message);
            Assert.Empty(llm.Requests);
            Assert.Empty(session.Host.Runs.All);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Review_or_plan_does_not_let_a_preexisting_edit_child_resume_in_build_mode(bool recovery)
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("edit", new { path = "a.txt", old_string = "one", new_string = "two" })
                .ThenAnswer("Done.")
                .ThenCall("edit", new { path = "a.txt", old_string = "two", new_string = "three" })
                .ThenAnswer("Done again.");
            var session = new Session(repo, llm, autoApprove: true);
            var first = await session.Host.StartAsync(SubagentKind.Edit, "Set a.txt to two.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal("two", repo.Read("a.txt"));
            Assert.True(first.Run!.CanAsk);
            int calls = llm.Requests.Count;
            if (recovery) session.Agent.Session.RequireRecoveryReview(1);
            else session.Agent.Session.Mode = AgentMode.Plan;
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.Host.AskAsync(first.Run, "Now set it to three.", NullAgentObserver.Instance, CancellationToken.None));
            Assert.Contains(recovery ? "Recovery review" : "Plan mode", denied.Message);
            Assert.Equal("two", repo.Read("a.txt"));
            Assert.Equal(calls, llm.Requests.Count);
        }

        [Fact]
        public async Task The_user_keeps_the_work_here()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("Here it is.");
            var session = new Session(repo, llm, new Chooser(subagent: false)).Talked();
            var done = await session.Host.RunAsync(Question, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Null(done.Run);
            Assert.Empty(session.Host.Runs.All);
            Assert.Equal("Here it is.", session.History.Last().Content);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Always_is_kept_for_the_project_until_it_is_forgotten(bool subagent)
        {
            using var repo = new TempRepo();
            var file = repo.Path_("approvals.json");
            var saved = new SavedApprovals(repo.Root, file);
            var session = new Session(repo, new ScriptedLlm().ThenAnswer("One."), new Chooser(subagent, always: true), saved: saved).Talked();
            await session.Host.RunAsync(Question, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(subagent, session.Places.Settled);

            // Another window, or the next start: it is read from the file and nobody is asked.
            var chooser = new Chooser(!subagent);
            var next = new Session(repo, new ScriptedLlm().ThenAnswer("Two."), chooser, saved: new SavedApprovals(repo.Root, file)).Talked();
            Assert.Equal(subagent, (await next.Host.RunAsync(Question, NullAgentObserver.Instance, CancellationToken.None)).Run is not null);
            Assert.Empty(chooser.Offers);

            var kept = Assert.Single(next.Context.Permissions.Approvals);
            Assert.Equal("Work a subagent can do: always " + (subagent ? "a subagent" : "this conversation"), kept.Text);
            Assert.True(next.Context.Permissions.Forget(new[] { kept }));
            Assert.Null(next.Places.Settled);

            // The setting comes before an answer.
            next.Context.Config.Agent.Subagent.Offer = " Subagent ";
            Assert.True(next.Places.Settled);
            Assert.Null(WorkPlaces.Setting("sometimes"));
        }

        [Fact]
        public async Task What_the_model_hands_over_is_asked_once_per_request()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "find the callers" })
                .ThenCall("subagent", new { task = "find the tests" })
                .ThenAnswer("I did it myself.")
                .ThenCall("subagent", new { task = "again" })
                .ThenAnswer("done");
            var chooser = new Chooser(subagent: false);
            var session = new Session(repo, llm, chooser, c => c.Agent.Subagent.Enabled = true);

            await session.Host.RunAsync("look", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(("find the callers", true), (Assert.Single(chooser.Offers).Task, chooser.Offers[0].ByModel));
            Assert.All(session.History.Where(m => m.Role == Roles.Tool), m => Assert.StartsWith("The user wants this done here", m.Content));
            Assert.Empty(session.Host.Runs.All);

            await session.Host.RunAsync("look", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(2, chooser.Offers.Count);
        }

        [Fact]
        public async Task Nobody_is_asked_while_edits_are_approved_without_asking()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenCall("subagent", new { task = "find the callers" }).ThenAnswer("None.").ThenAnswer("done");
            var chooser = new Chooser(subagent: false);
            var session = new Session(repo, llm, chooser, c => c.Agent.Subagent.Enabled = true, autoApprove: true);
            await session.Host.RunAsync("look", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Empty(chooser.Offers);
            var run = Assert.Single(session.Host.Runs.All);
            Assert.False(run.ByUser);
            Assert.Equal("it did not look at any code, so the report is a guess", run.Problem);
            Assert.Equal(SubagentState.Unfinished, run.State);
        }

        [Fact]
        public async Task A_subagent_is_started_and_asked_more_also_when_the_model_has_none()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .Then(new ChatResponse { Content = "An x.", Usage = new TokenUsage(100, 10) })
                .ThenAnswer("Only one.");
            var session = new Session(repo, llm);
            var first = await session.Host.StartAsync(SubagentKind.Explore, "What is in a.txt?", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((SubagentState.Done, "An x.", 110L, true), (first.Run!.State, first.Run.Report, first.Run.Tokens, first.Run.CanAsk));

            var shown = new Recorder();
            var second = await session.Host.AskAsync(first.Run!, "How many?", shown, CancellationToken.None);
            Assert.Same(first.Run, second.Run);
            Assert.Same(first.Run, Assert.Single(session.Host.Runs.All));

            // It still knows what it read, so an answer without another look is no guess.
            Assert.Equal((SubagentState.Done, "Only one.", null, 3), (first.Run.State, first.Run.Report, first.Run.Problem, first.Run.Steps));
            Assert.Equal(1, second.Result.Steps);
            Assert.Contains(llm.Requests[2].Messages, m => m.Role == Roles.Tool && m.Content!.Contains("x"));
            Assert.Equal("How many?", llm.Requests[2].Messages.Last().Content);
            Assert.Equal("text: Only one.", shown.Lines.Last());
            Assert.Equal(new[] { "What is in a.txt?", "[from subagent 1, explore]\nAn x.", "How many?", "[from subagent 1, explore]\nOnly one." }, session.History.Select(m => m.Content));
        }

        [Fact]
        public async Task A_review_needs_no_words_and_plan_mode_edits_nothing()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\ntwo\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("edit", new { path = "a.txt", old_string = "two", new_string = "2" })
                .ThenAnswer("Done.")
                .ThenAnswer("OK");
            var session = new Session(repo, llm, autoApprove: true);
            var none = await Assert.ThrowsAsync<InvalidOperationException>(() => session.Host.StartAsync(SubagentKind.Review, "", NullAgentObserver.Instance, CancellationToken.None));
            Assert.Equal("NexaCoder changed no files in this session. Say what to check: /agent review <what>", none.Message);

            await session.Agent.RunAsync("Write the numbers in a.txt as digits.", NullAgentObserver.Instance, CancellationToken.None);
            await session.Host.StartAsync(SubagentKind.Review, "", NullAgentObserver.Instance, CancellationToken.None);
            var given = llm.Requests.Last().Messages.Last().Content!;
            Assert.StartsWith("[What the user asked for]\nWrite the numbers in a.txt as digits.\n\n[What was changed for it]\n", given);
            Assert.Contains("\n-two\n+2", given);
            Assert.EndsWith("\n\n[Your task]\nCheck the changes above against what the user asked for.", given);
            await Assert.ThrowsAsync<ArgumentException>(() => session.Host.StartAsync(SubagentKind.Explore, " ", NullAgentObserver.Instance, CancellationToken.None));
            session.Agent.Session.Mode = AgentMode.Plan;
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.Host.StartAsync(SubagentKind.Edit, "Add a line.", NullAgentObserver.Instance, CancellationToken.None));
            Assert.Single(session.Host.Runs.All);
        }

        /// <summary>The code comes before the tests, and what has no room is named: a small window also has to hold the code around the changes.</summary>
        [Fact]
        public async Task A_review_gets_the_changes_of_every_request_as_far_as_they_fit()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "tests/ShopTests.txt", content = "class ShopTests { }\n" })
                .ThenAnswer("Done.")
                .ThenCall("write", new { path = "src/Shop.txt", content = "class Shop { }\n" })
                .ThenCall("write", new { path = "src/names.txt", content = string.Join("\n", Enumerable.Range(0, 380).Select(i => "the name of item " + i)) })
                .ThenAnswer("Done.")
                .ThenAnswer("WRONG\nsrc/Shop.txt:1");
            var session = new Session(repo, llm, autoApprove: true);
            await session.Agent.RunAsync("Add the list for later.", NullAgentObserver.Instance, CancellationToken.None);
            await session.Agent.RunAsync("Add the shop.", NullAgentObserver.Instance, CancellationToken.None);
            await session.Host.StartAsync(SubagentKind.Review, "Is the shop right?", NullAgentObserver.Instance, CancellationToken.None);

            var given = llm.Requests.Last().Messages.Last().Content!;
            Assert.StartsWith("[What the user asked for]\n1. Add the list for later.\n2. Add the shop.\n\n[What was changed for it]\n", given);
            Assert.InRange(given.IndexOf("class Shop {", StringComparison.Ordinal), 0, given.IndexOf("class ShopTests", StringComparison.Ordinal));
            Assert.DoesNotContain("the name of item", given);
            Assert.EndsWith("\nChanged too, but not shown here: src/names.txt. Look at them with the changes tool (all: true, path).\n\n[Your task]\nIs the shop right?", given);
        }

        /// <summary>It has no tool for a change: the note only cost it steps.</summary>
        [Fact]
        public async Task A_subagent_that_only_reads_is_not_told_to_make_the_change()
        {
            using var repo = new TempRepo();
            for (int i = 0; i < 9; i++) repo.Write($"src/a{i}.txt", "x" + i + "\n");
            var llm = new ScriptedLlm();
            for (int i = 0; i < 9; i++) llm.ThenCall("read", new { path = $"src/a{i}.txt" });
            llm.ThenAnswer("It is in a3.");
            var session = new Session(repo, llm, set: c => c.Agent.Subagent.MaxSteps.Explore = 12);
            await session.Host.StartAsync(SubagentKind.Explore, "Fix the wrong total in src: find the place where it is added up twice.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.DoesNotContain(llm.Requests.Last().Messages, m => m.Content?.Contains("make the change now") == true || m.Content?.Contains("nothing is changed yet") == true);
            Assert.Contains(llm.Requests.Last().Messages, m => m.Content?.Contains("steps are left") == true);
        }

        /// <summary>Gives the first answers; the request after them waits until it is cancelled, and "went on" comes after that.</summary>
        sealed class Waits : ILlmClient
        {
            readonly Queue<ChatResponse> _first;
            bool _waited;

            public Waits(params ChatResponse[] first) => _first = new Queue<ChatResponse>(first);

            public async Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                if (_first.Count > 0) return _first.Dequeue();
                if (_waited) return new ChatResponse { Content = "went on" };
                _waited = true;
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("not reached");
            }
        }

        static ChatResponse Call(string name, string arguments, string content = "") => new() { Content = content, ToolCalls = new[] { new ToolCall(ToolCallIds.New(), name, arguments) } };

        [Fact]
        public async Task Stopping_a_subagent_lets_the_agent_go_on()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            var llm = new Waits(Call("subagent", "{\"task\":\"look\"}"), Call("read", "{\"path\":\"a.txt\"}", "So far: a.txt holds an x."));
            var session = new Session(repo, llm, set: c => c.Agent.Subagent.Enabled = true);
            SubagentRun? run = null;
            session.Host.Runs.Watch = started =>
            {
                run = started;
                started.Changed += () =>
                {
                    if (started.Steps == 2) started.Stop();
                };
                return null;
            };

            var done = await session.Host.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal((AgentStopReason.Completed, "went on"), (done.Result.Reason, done.Result.FinalText));
            Assert.Equal((SubagentState.Stopped, "the user stopped it", "So far: a.txt holds an x."), (run!.State, run.Problem, run.Report));
            Assert.Contains("Not finished: the user stopped it. What it has so far:\nSo far: a.txt holds an x.", session.History.Single(m => m.Role == Roles.Tool).Content);
            run.Stop(); // nothing to stop any more
            Assert.Equal(SubagentState.Stopped, run.State);
        }

        [Fact]
        public async Task Stopping_the_users_own_subagent_leaves_a_whole_conversation()
        {
            using var repo = new TempRepo();
            using var stop = new CancellationTokenSource();
            var session = new Session(repo, new Waits());
            session.Host.Runs.Watch = run =>
            {
                run.Changed += () =>
                {
                    if (run.Steps == 1) stop.Cancel();
                };
                return null;
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Host.StartAsync(SubagentKind.Explore, "Look.", NullAgentObserver.Instance, stop.Token));
            Assert.Equal(new[] { "Look.", "[from subagent 1, explore]\n(It was stopped or failed before it had a report.)" }, session.History.Select(m => m.Content));
            Assert.Equal(SubagentState.Stopped, Assert.Single(session.Host.Runs.All).State);
        }

        [Fact]
        public void Only_so_many_runs_are_kept_and_never_one_that_works_is_dropped()
        {
            var runs = new SubagentRuns();
            var working = new SubagentRun(SubagentKind.Explore, "1", byUser: false);
            runs.Add(working);
            for (int i = 0; i < SubagentRuns.Kept + 5; i++)
            {
                var run = new SubagentRun(SubagentKind.Explore, "x", byUser: false);
                runs.Add(run);
                run.End(SubagentState.Done, "r", null);
            }

            Assert.Equal(SubagentRuns.Kept, runs.All.Count);
            Assert.Same(working, runs.All[0]);
            Assert.Equal(SubagentRuns.Kept + 6, runs.All.Last().Number);
            Assert.Null(runs.Find(2));
        }

        [Theory]
        [InlineData(1, 5, 15, 300)]       // a fast model: five minutes, as before
        [InlineData(60, 40, 15, 960)]     // 40 s for each step: all 15 fit
        [InlineData(400, 90, 15, 1800)]   // half an hour at most
        public void The_time_of_a_subagent_follows_the_speed_of_the_model(double before, double perStep, int maxSteps, int seconds) =>
            Assert.Equal(seconds, SubagentRunner.TimeLimit.For(before, perStep, maxSteps));

        [Fact]
        public void What_agent_is_asked_for()
        {
            var runs = new SubagentRuns();
            runs.Add(new SubagentRun(SubagentKind.Explore, "x", byUser: true));
            (AgentAction, int?, string, string) Read(string argument)
            {
                var c = AgentCommand.Read(argument, runs);
                return (c.Action, c.Number, c.Kind.Name, c.Text);
            }

            Assert.Equal((AgentAction.Show, null, "explore", ""), Read(" "));
            Assert.Equal((AgentAction.Show, 1, "explore", ""), Read("1"));
            Assert.Equal((AgentAction.AskMore, 1, "explore", "and the tests?"), Read("1  and the tests?"));
            Assert.Equal((AgentAction.Start, null, "explore", "2 files that differ"), Read("2 files that differ"));
            Assert.Equal((AgentAction.Start, null, "review", ""), Read("review"));
            Assert.Equal((AgentAction.Start, null, "edit", "rename A"), Read("Edit rename A"));
            Assert.Equal((AgentAction.Start, null, "explore", Question), Read(Question));
            Assert.True(AgentCommand.Read("explore", runs).LacksTask);
            Assert.False(AgentCommand.Read("review", runs).LacksTask);
        }

        [Theory]
        [InlineData("s", true, false)]
        [InlineData(" H ", false, false)]
        [InlineData("as", true, true)]
        [InlineData("always here", false, true)]
        public void The_console_reads_the_choice(string answer, bool subagent, bool always) => Assert.Equal(new SubagentChoice(subagent, always), ConsoleUi.ReadChoice(answer));

        [Fact]
        public void The_console_asks_again_after_another_answer() => Assert.Null(ConsoleUi.ReadChoice("y"));

        // ---- the desktop app ---------------------------------------------------------------

        static string ToolCall(string json) => ("<tool_call>\n" + json + "\n</tool_call>").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

        static async Task<MainViewModel> OpenAsync(TempRepo repo, DesktopTests.LocalServer server, string agent = "", int window = 32768)
        {
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\", \"toolMode\": \"text\", \"contextWindow\": " + window + " }, \"build\": { \"verify\": \"off\" }, " +
                "\"agent\": { \"typeMapChars\": 0, \"selfReview\": false" + agent + " } }");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json")) { ApprovalsFile = repo.Path_("approvals.json") };
            await model.OpenFolderAsync(repo.Root);
            return model;
        }

        [Fact]
        public async Task The_window_offers_and_starts_an_own_agent()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            repo.Write(".agents/agents/map-check.md", "---\ndescription: Compares the map\n---\nSay OK for each row that fits.\n");
            using var server = new DesktopTests.LocalServer(ToolCall("{\"name\": \"read\", \"arguments\": {\"path\": \"a.txt\"}}"), "OK (a.txt:1).");
            var model = await OpenAsync(repo, server);
            model.Prompt = "/agent m";
            Assert.Equal("/agent map-check <task>", Assert.Single(model.Suggestions).Usage);
            Assert.True(model.AcceptSuggestion(run: true));
            Assert.Equal("/agent map-check ", model.Prompt); // the task is still missing
            Assert.Empty(model.Suggestions);

            await model.ExecuteCommandAsync("/agent map-check Is a.txt right?");
            var entry = Assert.Single(model.Subagents);
            Assert.Equal(("map-check 1", "Is a.txt right?"), (entry.Name, entry.Run.Task));

            await model.ExecuteCommandAsync("/agent new review");
            Assert.Equal("The name \"review\" is taken by NexaCoder itself.", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            await model.ExecuteCommandAsync("/agent map-check");
            Assert.Equal("Say what it has to do: /agent map-check <task>\nmap-check: Compares the map", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            await model.ExecuteCommandAsync("/agent new");
            Assert.EndsWith("\nYour own agents:\n  map-check: Compares the map (explore, .agents/agents/map-check.md)", model.Feed.Items.OfType<NoticeItem>().Last().Text);
        }

        [Fact]
        public async Task The_window_lists_a_subagent_shows_its_conversation_and_asks_it_more()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            using var server = new DesktopTests.LocalServer(ToolCall("{\"name\": \"read\", \"arguments\": {\"path\": \"a.txt\"}}"), "An x.", "Only one.", "Hello.");
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.BeforePost = async index =>
            {
                if (index != 1) return;
                entered.TrySetResult(true);
                await Task.WhenAny(release.Task, Task.Delay(Patience.Long));
            };
            var model = await OpenAsync(repo, server);
            await model.ExecuteCommandAsync("/agent");
            Assert.StartsWith("No subagent has worked in this session yet.", model.Feed.Items.OfType<NoticeItem>().Last().Text);

            var working = model.ExecuteCommandAsync("/agent What is in a.txt?");
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, Task.Delay(15_000)));
            var entry = Assert.Single(model.Subagents);
            Assert.True(model.HasRunningSubagent);
            Assert.Same(entry, model.RunningSubagent);
            Assert.StartsWith("working · ", entry.Status);
            Assert.Matches("^[0-9]+s · 2 steps$", entry.ShortStatus);

            entry.OpenCommand.Execute(null);
            Assert.Same(entry.Feed, model.ShownFeed);
            Assert.True(entry.IsShown);
            Assert.False(model.HasRunningSubagent); // it is on the screen
            Assert.StartsWith("This subagent is still working", model.PromptPlaceholder);
            model.Prompt = "How many?";
            await model.SubmitAsync();
            Assert.Equal("How many?", model.Prompt); // it stays for later
            Assert.StartsWith("It still works on its task.", entry.Feed.Items.OfType<NoticeItem>().Last().Text);

            release.TrySetResult(true);
            await working;
            Assert.Equal("What is in a.txt?", entry.Feed.Items.OfType<UserItem>().Single().Text);
            Assert.Equal("read", entry.Feed.Items.OfType<StepsItem>().Single().Steps.OfType<ToolItem>().Single().Name);
            Assert.Equal("An x.", entry.Feed.Items.OfType<AssistantItem>().Last().Text);
            Assert.StartsWith("done · ", entry.Feed.Items.OfType<FooterItem>().Single().Text);
            Assert.Equal("An x.", model.Feed.Items.OfType<AssistantItem>().Single().Text);
            Assert.StartsWith("Subagent explore 1 · ", model.Feed.Items.OfType<FooterItem>().Single().Text);

            await model.SubmitAsync();
            Assert.Equal("", model.Prompt);
            Assert.Equal("Only one.", entry.Feed.Items.OfType<AssistantItem>().Last().Text);
            Assert.Equal("Only one.", model.Feed.Items.OfType<AssistantItem>().Last().Text);
            Assert.Same(entry, Assert.Single(model.Subagents));
            Assert.Equal(2, entry.Feed.Items.OfType<FooterItem>().Count());

            await model.ExecuteCommandAsync("/help"); // it answers in the main conversation
            Assert.Same(model.Feed, model.ShownFeed);
            model.OpenSubagent(entry);
            model.CloseSubagentCommand.Execute(null);
            Assert.Same(model.Feed, model.ShownFeed);
            await model.ExecuteCommandAsync("/agent 1");
            Assert.Same(entry, model.ShownSubagent);
            await model.ExecuteCommandAsync("/new");
            await McpClientTests.WaitUntil(() => model.Subagents.Count == 0);
            Assert.Null(model.ShownSubagent);
        }

        [Fact]
        public async Task The_window_asks_where_a_wide_question_is_answered()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            var filled = string.Join(" ", Enumerable.Repeat("It takes orders and sends them.", 400));
            using var server = new DesktopTests.LocalServer(filled, ToolCall("{\"name\": \"read\", \"arguments\": {\"path\": \"a.txt\"}}"), "It ends in a.txt:1.", "Here.");
            var model = await OpenAsync(repo, server, window: 8192);
            model.Prompt = "고마워";
            await model.SubmitAsync();

            model.Prompt = Question;
            var request = model.SubmitAsync();
            await McpClientTests.WaitUntil(() => model.Feed.PendingChoice is not null);
            var choice = model.Feed.PendingChoice!;
            Assert.Equal("", choice.Task); // the request is just above
            choice.AlwaysSubagentCommand.Execute(null);
            Assert.Equal("✓ In a subagent, always (/permissions forgets it)", choice.ResultText);
            await request;
            Assert.Equal("It ends in a.txt:1.", model.Feed.Items.OfType<AssistantItem>().Last().Text);
            Assert.Equal(SubagentState.Done, Assert.Single(model.Subagents).State);
            Assert.Equal("1 always allowed", model.ApprovalsText);
        }

        [Fact]
        public async Task A_question_is_also_shown_in_the_subagent_on_the_screen()
        {
            using var repo = new TempRepo();
            repo.Write(".env", "KEY=1\n");
            using var server = new DesktopTests.LocalServer(ToolCall("{\"name\": \"read\", \"arguments\": {\"path\": \".env\"}}"), "No key for me.");
            var model = await OpenAsync(repo, server);
            var working = model.ExecuteCommandAsync("/agent What is in .env?");
            await McpClientTests.WaitUntil(() => model.Feed.PendingPermission is not null);
            var pending = model.Feed.PendingPermission!;
            Assert.DoesNotContain(pending, model.Subagents.Single().Feed.Items);
            model.OpenSubagent(model.Subagents.Single());
            Assert.Contains(pending, model.ShownFeed.Items);
            pending.RejectCommand.Execute(null);
            await working;
            Assert.Equal("No key for me.", model.Feed.Items.OfType<AssistantItem>().Last().Text);
        }

        [Fact]
        public async Task A_subagent_gets_the_code_its_task_is_about()
        {
            using var repo = new TempRepo();
            repo.Write("App.csproj", "<Project />");
            repo.Write("Orders.cs", "class Orders\n{\n    public void Submit() { new Store().Save(); }\n}\nclass Store\n{\n    public void Save() { }\n}\n");
            using var server = new DesktopTests.LocalServer("Submit calls Store.Save (Orders.cs:3).");
            var model = await OpenAsync(repo, server);
            await model.ExecuteCommandAsync("/agent Orders.Submit 호출 흐름을 분석해줘");

            // It called no tool, but the code came with the task.
            Assert.Equal((SubagentState.Done, (string?)null), (model.Subagents.Single().Run.State, model.Subagents.Single().Run.Problem));
        }
    }
}
