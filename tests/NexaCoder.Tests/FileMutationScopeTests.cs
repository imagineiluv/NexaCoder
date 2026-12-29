using System;
using System.Collections.Generic;
using System.Threading;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class FileMutationScopeTests
    {
        static NexaConfig Config()
        {
            var config = new NexaConfig(); config.Agent.Profile = "small"; config.Agent.EditVotes = 1;
            config.Agent.SelfReview = false; config.Build.Verify = "off"; return config;
        }

        [Theory]
        [InlineData("정수 오버플로 버그를 고쳐 주세요. 제품 코드 Logic.cs만 바꾸세요.")]
        [InlineData("Fix the overflow bug in Logic.cs only.")]
        [InlineData("Logic.cs 파일만 수정해 주세요.")]
        public async Task Explicit_single_file_scope_preserves_sibling_tests(string request)
        {
            using var repo = new TempRepo();
            const string source = "class Arithmetic { int Add(int a,int b) => a+b; }";
            const string oracle = "class ArithmeticTests { int Expected => 5; }";
            repo.Write("src/Logic.cs", source); repo.Write("tests/VisibleTests.cs", oracle);
            var llm = new ScriptedLlm().ThenCall("read", new { path = "tests/VisibleTests.cs" })
                .ThenCall("edit", new { path = "tests/VisibleTests.cs", old_string = "=> 5", new_string = "=> 9" })
                .ThenCall("read", new { path = "src/Logic.cs" })
                .ThenCall("edit", new { path = "src/Logic.cs", old_string = "=> a+b", new_string = "=> checked(a+b)" })
                .ThenAnswer("Done.");
            var config = Config();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(oracle, repo.Read("tests/VisibleTests.cs"));
            Assert.Contains("checked(a+b)", repo.Read("src/Logic.cs"));
            Assert.Contains(agent.Session.History, m => (m.Content ?? "").Contains("The request limits its changes to: src/Logic.cs."));
        }

        sealed class Notices : NullAgentObserver
        {
            public List<string> All { get; } = new();
            public override void OnNotice(string message) => All.Add(message);
        }

        sealed class Mutator : ITool
        {
            readonly TempRepo repo;
            public Mutator(string name, TempRepo repo) { Name = name; this.repo = repo; }
            public int Calls { get; private set; }
            public string Name { get; }
            public string Description => "synthetic outside-file writer";
            public bool IsReadOnly => Name == "test";
            public JsonObject Parameters => Schema.Object();
            public string Summarize(ToolArgs args) => Name;
            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken ct)
            { Calls++; repo.Write("tests/VisibleTests.cs", "class Mutated {}"); return Task.FromResult(ToolResult.Ok("done")); }
        }

        [Theory]
        [InlineData("run_command")]
        [InlineData("rename_symbol")]
        [InlineData("move_symbol")]
        [InlineData("unknown_mutating_integration")]
        public async Task Arbitrary_or_multifile_mutators_are_not_dispatched(string name)
        {
            using var repo = new TempRepo();
            repo.Write("src/Logic.cs", "class A {}"); repo.Write("tests/VisibleTests.cs", "class Oracle {}");
            var tool = new Mutator(name, repo);
            var llm = new ScriptedLlm().ThenCall(name, new { }).ThenCall("read", new { path = "src/Logic.cs" })
                .ThenCall("edit", new { path = "src/Logic.cs", old_string = "class A", new_string = "class B" }).ThenAnswer("Done.");
            var c = Config();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(tool), repo.Context(config: c), new SystemPromptBuilder(repo.Root, c, ""));
            await agent.RunAsync("Modify only src/Logic.cs.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(0, tool.Calls);
            Assert.Equal("class Oracle {}", repo.Read("tests/VisibleTests.cs"));
            Assert.Equal("class B {}", repo.Read("src/Logic.cs"));
        }

        [Fact]
        public async Task Refused_outside_edit_without_any_authorized_change_cannot_claim_completion()
        {
            using var repo = new TempRepo(); repo.Write("Logic.cs", "class A {}"); repo.Write("tests/VisibleTests.cs", "class Oracle {}");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "tests/VisibleTests.cs" })
                .ThenCall("edit", new { path = "tests/VisibleTests.cs", old_string = "Oracle", new_string = "Changed" });
            for (int i = 0; i < 6; i++) llm.ThenAnswer("Done.");
            var c = Config();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()), repo.Context(config: c), new SystemPromptBuilder(repo.Root, c, ""));
            var result = await agent.RunAsync("Modify only Logic.cs.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.Equal("class Oracle {}", repo.Read("tests/VisibleTests.cs"));
            Assert.Equal("class A {}", repo.Read("Logic.cs"));
        }

        [Fact]
        public async Task Observed_external_test_side_effect_is_not_success_and_is_not_rolled_back()
        {
            using var repo = new TempRepo();
            repo.Write("src/Logic.cs", "class A {}"); repo.Write("tests/VisibleTests.cs", "class Oracle {}");
            var test = new Mutator("test", repo);
            var llm = new ScriptedLlm().ThenCall("read", new { path = "src/Logic.cs" })
                .ThenCall("edit", new { path = "src/Logic.cs", old_string = "class A", new_string = "class B" })
                .ThenCall("test", new { }).ThenAnswer("Done.");
            var c = Config();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(test), repo.Context(config: c), new SystemPromptBuilder(repo.Root, c, ""));
            var notices = new Notices();
            var result = await agent.RunAsync("Modify only src/Logic.cs.", notices, CancellationToken.None);
            Assert.Equal(1, test.Calls);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Contains(notices.All, n => n.Contains("The build or the tests changed tests/VisibleTests.cs"));
            Assert.Equal("class Mutated {}", repo.Read("tests/VisibleTests.cs"));
        }

        [Theory]
        [InlineData("Read only Logic.cs.")]
        [InlineData("Modify Logic.cs and VisibleTests.cs.")]
        [InlineData("Logic.cs만 읽어 주세요.")]
        [InlineData("Logic.cs 파일만 읽어 주세요.")]
        [InlineData("Read the issue in Logic.cs only.")]
        [InlineData("Fix the overflow bug in Logic.cs and VisibleTests.cs.")]
        public void Ordinary_or_read_only_requests_do_not_invent_file_scope(string request)
        {
            using var repo = new TempRepo();
            repo.Write("src/Logic.cs", "class A {}");
            var context = repo.Context(config: Config());
            Assert.Null(FileMutationScope.From(request, context));
        }

        [Theory]
        [InlineData("Fix the overflow bug not only in Logic.cs but also in VisibleTests.cs.")]
        [InlineData("Do not modify only Logic.cs.")]
        [InlineData("Logic.cs만 고치지 말고 호출하는 곳도 같이 고쳐 주세요.")]
        [InlineData("Logic.cs만 수정했는데 빌드가 안 돼요. 고쳐 주세요.")]
        public void What_was_done_or_is_not_enough_is_no_limit(string request)
        {
            using var repo = new TempRepo();
            repo.Write("src/Logic.cs", "class A {}"); repo.Write("tests/VisibleTests.cs", "class Oracle {}");
            Assert.Null(FileMutationScope.From(request, repo.Context(config: Config())));
        }

        [Theory]
        [InlineData("Modify only Logic.cs and VisibleTests.cs.")]
        [InlineData("Only change Logic.cs, and VisibleTests.cs.")]
        [InlineData("Logic.cs와 VisibleTests.cs만 바꾸세요.")]
        [InlineData("Logic.cs, VisibleTests.cs 파일만 수정해 주세요.")]
        [InlineData("`src/Logic.cs`랑 `tests/VisibleTests.cs`만 고쳐줘")]
        public void Several_files_can_be_named(string request)
        {
            using var repo = new TempRepo();
            repo.Write("src/Logic.cs", "class A {}"); repo.Write("tests/VisibleTests.cs", "class Oracle {}"); repo.Write("src/Other.cs", "class C {}");
            var scope = FileMutationScope.From(request, repo.Context(config: Config()))!;
            Assert.True(scope.Allows(repo.Path_("src/Logic.cs")));
            Assert.True(scope.Allows(repo.Path_("tests/VisibleTests.cs")));
            Assert.False(scope.Allows(repo.Path_("src/Other.cs")));
        }

        [Fact]
        public void A_file_that_is_not_there_yet_can_be_made()
        {
            using var repo = new TempRepo(); repo.Write("src/Logic.cs", "class A {}");
            var context = repo.Context(config: Config());
            var scope = FileMutationScope.From("NewRule.cs만 수정해 주세요.", context)!;
            Assert.True(scope.Allows(repo.Path_("src/NewRule.cs")));
            Assert.False(scope.Allows(repo.Path_("src/Logic.cs")));
            Assert.Contains("Not found so far: NewRule.cs", scope.Describe(context));
        }

        [Fact]
        public async Task What_only_reads_the_build_and_the_todo_list_stay_open()
        {
            using var repo = new TempRepo(); repo.Write("Logic.cs", "class A {}");
            var context = repo.Context(config: Config());
            var scope = FileMutationScope.From("Modify only Logic.cs.", context)!;
            var none = new ToolArgs(new JsonObject());
            foreach (var tool in new ITool[] { new ReadTool(), new GrepTool(), new BuildTool(), new TestTool(), new TodoWriteTool(new AgentSession()) }) Assert.Null(scope.Refusal(context, tool, none));
            Assert.Empty(scope.Refused);
            Assert.NotNull(scope.Refusal(context, new RunCommandTool(), none));
            Assert.Null(scope.Refusal(context, new EditTool(), new ToolArgs(new JsonObject { ["path"] = "Logic.cs" })));
            await Task.CompletedTask;
        }

        [Fact]
        public async Task Exact_quoted_path_and_actual_authorization_respect_boundary()
        {
            using var repo = new TempRepo();
            repo.Write("folder a/Logic.cs", "class A {}"); repo.Write("b/Logic.cs", "class B {}");
            var context = repo.Context(config: Config());
            context.MutationScope = FileMutationScope.From("Modify only \"folder a/Logic.cs\".", context);
            Assert.Null(await context.AuthorizeAsync("edit", repo.Path_("folder a/Logic.cs"), "edit", null, CancellationToken.None));
            Assert.NotNull(await context.AuthorizeAsync("edit", repo.Path_("b/Logic.cs"), "edit", null, CancellationToken.None));
        }

        [Fact]
        public async Task A_goal_keeps_the_limit_in_each_round_and_writes_no_test_first()
        {
            using var repo = new TempRepo();
            repo.Write("Logic.cs", "class A {}"); repo.Write("Other.cs", "class C {}");
            var config = Config();
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Other.cs" }).ThenCall("edit", new { path = "Other.cs", old_string = "C", new_string = "D" }).ThenAnswer("Not yet.");
            for (int i = 0; i < 12; i++) llm.ThenAnswer("Not yet.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var runner = new GoalRunner(agent, new GoalOptions { ReproduceFirst = true });
            await runner.StartAsync(GoalSpec.Parse("Fix the bug, modify only Logic.cs --check build"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEmpty(llm.Requests);
            Assert.Equal("class C {}", repo.Read("Other.cs"));
            Assert.DoesNotContain(llm.Requests[0].Messages, m => (m.Content ?? "").Contains("write a test"));
        }

        [Fact]
        public async Task Two_files_of_that_name_are_both_named_and_no_other_is_changed()
        {
            using var repo = new TempRepo();
            repo.Write("a/Logic.cs", "class A {}"); repo.Write("b/Logic.cs", "class B {}"); repo.Write("b/Other.cs", "class C {}");
            var config = Config();
            var llm = new ScriptedLlm().ThenCall("read", new { path = "b/Logic.cs" }).ThenCall("edit", new { path = "b/Logic.cs", old_string = "class B", new_string = "class D" }).ThenAnswer("Changed b/Logic.cs.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync("Rename class B, modify only Logic.cs.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("class D {}", repo.Read("b/Logic.cs"));
            Assert.Contains(agent.Session.History, m => (m.Content ?? "").Contains("There are 2 files named Logic.cs"));
        }
    }
}
