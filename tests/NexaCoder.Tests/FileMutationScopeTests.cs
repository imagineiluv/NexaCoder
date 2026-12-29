using System;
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
            Assert.Contains(agent.Session.History, m => (m.Content ?? "").Contains("file-only"));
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
            var result = await agent.RunAsync("Modify only src/Logic.cs.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(1, test.Calls);
            Assert.Equal(AgentStopReason.CheckFailed, result.Reason);
            Assert.Contains("outside-file change", result.FinalText);
            Assert.Equal("class Mutated {}", repo.Read("tests/VisibleTests.cs"));
        }

        [Theory]
        [InlineData("Read only Logic.cs.")]
        [InlineData("Modify Logic.cs and VisibleTests.cs.")]
        [InlineData("Logic.cs만 읽어 주세요.")]
        [InlineData("Logic.cs 파일만 읽어 주세요.")]
        [InlineData("Read the issue in Logic.cs only.")]
        [InlineData("Fix the overflow bug in Logic.cs and VisibleTests.cs.")]
        [InlineData("Fix the overflow bug not only in Logic.cs but also in VisibleTests.cs.")]
        public void Ordinary_or_read_only_requests_do_not_invent_file_scope(string request)
        {
            using var repo = new TempRepo();
            repo.Write("src/Logic.cs", "class A {}");
            var context = repo.Context(config: Config());
            Assert.Null(FileMutationScope.From(request, context));
        }

        [Theory]
        [InlineData("Modify only Logic.cs and VisibleTests.cs.")]
        [InlineData("Logic.cs와 VisibleTests.cs만 바꾸세요.")]
        [InlineData("Do not modify only Logic.cs.")]
        public void Ambiguous_or_negated_scope_never_grants_a_path(string request)
        {
            using var repo = new TempRepo();
            repo.Write("src/Logic.cs", "class A {}"); repo.Write("tests/VisibleTests.cs", "class Oracle {}");
            var context = repo.Context(config: Config());
            var scope = FileMutationScope.From(request, context);
            Assert.NotNull(scope?.Problem);
        }

        [Fact]
        public async Task Exact_quoted_path_and_actual_authorization_respect_boundary()
        {
            using var repo = new TempRepo();
            repo.Write("folder a/Logic.cs", "class A {}"); repo.Write("b/Logic.cs", "class B {}");
            var context = repo.Context(config: Config());
            context.MutationScope = FileMutationScope.From("Modify only \"folder a/Logic.cs\".", context);
            Assert.Null(context.MutationScope?.Problem);
            Assert.Null(await context.AuthorizeAsync("edit", repo.Path_("folder a/Logic.cs"), "edit", null, CancellationToken.None));
            Assert.NotNull(await context.AuthorizeAsync("edit", repo.Path_("b/Logic.cs"), "edit", null, CancellationToken.None));
        }

        [Fact]
        public async Task Goal_copy_and_reproduction_mode_do_not_bypass_single_file_boundary()
        {
            using var repo = new TempRepo(); repo.Write("Logic.cs", "class A {}");
            var config = Config(); var llm = new ScriptedLlm();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var runner = new GoalRunner(agent, new GoalOptions());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartAsync(
                GoalSpec.Parse("Modify only Logic.cs --check build"), NullAgentObserver.Instance, CancellationToken.None));
            Assert.Contains("file-only", error.Message);
            Assert.Empty(llm.Requests);
            Assert.Equal("class A {}", repo.Read("Logic.cs"));
        }

        [Fact]
        public async Task Ambiguous_basename_does_not_guess()
        {
            using var repo = new TempRepo();
            repo.Write("a/Logic.cs", "class A {}"); repo.Write("b/Logic.cs", "class B {}");
            var config = Config(); var llm = new ScriptedLlm();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync("Modify only Logic.cs.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.Contains("ambiguous", result.FinalText, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(llm.Requests);
        }
    }
}
