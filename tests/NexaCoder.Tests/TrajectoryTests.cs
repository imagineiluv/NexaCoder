using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class TrajectoryTests
    {
        /// <summary>A build that fails while A.cs says "broken".</summary>
        sealed class FileBuild : ITool
        {
            public string Name => "build";
            public string Description => "fake build";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "build";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                bool passed = !File.ReadAllText(Path.Combine(context.Root, "A.cs")).Contains("broken");
                var text = passed ? "Build succeeded" : "Build FAILED: A.cs(1,1): error CS1002: ; expected";
                context.Verification.Record(new CheckJob { IsDefaultTarget = true, Display = "fake" }, new CheckReport(passed ? CheckOutcome.Passed : CheckOutcome.Failed, text), context.Backups.Version);
                return Task.FromResult(new ToolResult(text, !passed));
            }
        }

        static (CodingAgent Agent, string Folder) Create(TempRepo repo, ILlmClient llm)
        {
            repo.Write("A.cs", "class A { }\n");
            var config = new NexaConfig();
            config.Llm.Model = "small";
            config.Build.MaxFixAttempts = 0;
            var folder = Path.Combine(repo.Root, ".nexacoder", "sessions");
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new WriteTool()).Add(new FileBuild());
            var agent = new CodingAgent(llm, tools, repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""), log: new TranscriptLog(Path.Combine(folder, "s1.jsonl")));
            return (agent, folder);
        }

        static Task<AgentRunResult> Ask(CodingAgent agent, string request) => agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

        [Fact]
        public async Task Only_requests_with_a_passed_check_are_exported()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "A.cs" }).ThenAnswer("It is an empty class.")
                .ThenCall("write", new { path = "A.cs", content = "class A { int x; }\n" }).ThenAnswer("Added x.")
                .ThenCall("write", new { path = "A.cs", content = "class A { int broken; }\n" }).ThenAnswer("Added y.").ThenAnswer("It does not build.")
                .ThenCall("write", new { path = "A.cs", content = "class A { int z; }\n" }).ThenAnswer("Added z.");
            var (agent, folder) = Create(repo, llm);
            await Ask(agent, "what is A?");
            await Ask(agent, "add x");
            await Ask(agent, "add y");
            await Ask(agent, "add z");
            agent.Undo.Undo(agent.Undo.PlanUndo()!);

            var read = Trajectories.Read(Path.Combine(folder, "s1.jsonl"));
            Assert.Equal(new[] { "what is A?", "add x", "add y", "add z" }, read.Select(t => t.Request));
            Assert.Equal(new[] { false, true, false, false }, read.Select(t => t.Passed));
            Assert.Equal(new[] { true, true, false, false }, read.Select(t => t.Usable));

            var target = repo.Path_("out.jsonl");
            Assert.Equal((4, 1), ExportCommand.Export(new[] { folder }, true, target));
            var line = JsonNode.Parse(File.ReadAllLines(target).Single())!;
            Assert.Equal(new[] { "system", "user", "assistant", "user", "assistant", "tool", "assistant" }, line["messages"]!.AsArray().Select(m => (string?)m!["role"]));
            Assert.Equal("what is A?", (string?)line["messages"]![1]!["content"]);
            Assert.Equal("write", (string?)line["messages"]![4]!["tool_calls"]![0]!["function"]!["name"]);
            Assert.Equal(new[] { "build", "read", "write" }, line["tools"]!.AsArray().Select(t => (string?)t!["function"]!["name"]).OrderBy(n => n));
            Assert.Equal("small", (string?)line["nexacoder"]!["model"]);
            Assert.Equal("build", (string?)line["nexacoder"]!["check"]);

            agent.Undo.Redo(agent.Undo.PlanRedo()!);
            Assert.Equal((4, 2), ExportCommand.Export(new[] { folder }, true, target));
            Assert.Equal((4, 3), ExportCommand.Export(new[] { folder }, false, target));
        }

        [Fact]
        public async Task A_passed_eval_counts_as_the_check()
        {
            using var repo = new TempRepo();
            var (agent, folder) = Create(repo, new ScriptedLlm().ThenAnswer("42"));
            await Ask(agent, "how many?");
            var path = Path.Combine(folder, "s1.jsonl");
            File.WriteAllText(Path.ChangeExtension(path, ".json"), "{}");
            EvalRunner.KeepTranscript(repo.Path_("results"), repo.Root, "count");
            var kept = Path.Combine(repo.Path_("results"), "trajectories", "count-s1.jsonl");
            File.AppendAllText(kept, "{\"role\":\"us"); // still being written
            var only = Trajectories.Read(kept).Single();
            Assert.True(only.Passed);
            Assert.Equal("count", only.Task);
        }

        [Fact]
        public async Task A_similar_request_that_passed_is_shown_as_an_example()
        {
            using var repo = new TempRepo();
            var (agent, folder) = Create(repo, new ScriptedLlm()
                .ThenCall("read", new { path = "A.cs" }).ThenCall("read", new { path = "missing.cs" }).ThenCall("write", new { path = "A.cs", content = "class A { int broken; }\n" })
                .ThenCall("build", new { }).ThenCall("write", new { path = "A.cs", content = "class A { int discount; }\n" }).ThenCall("build", new { }).ThenAnswer("Added.")
                .ThenCall("write", new { path = "A.cs", content = "class A { int broken; }\n" }).ThenAnswer("Added.").ThenAnswer("It does not build."));
            await Ask(agent, "주문에 할인 필드를 추가해 줘");
            await Ask(agent, "주문에 할인율 필드를 추가해 줘");
            File.Copy(Path.Combine(folder, "s1.jsonl"), Path.Combine(folder, "s1.sub-1.jsonl"));

            var examples = new SimilarExample(folder, "s2");
            var note = examples.For("주문에 배송비 필드 추가");
            Assert.NotNull(note);
            Assert.EndsWith("Request: 주문에 할인 필드를 추가해 줘\n1. read A.cs\n2. write A.cs\n3. build: failed\n4. write A.cs\n5. build: passed", note);
            Assert.Null(examples.For("fix the crash in the login window"));
            Assert.Null(examples.For("로그인 창 색을 추가"));
            Assert.Null(new SimilarExample(folder, "s1").For("주문에 배송비 필드 추가")); // this very session
            Assert.Null(new SimilarExample(repo.Path_("none"), "s2").For("주문에 배송비 필드 추가"));

            var llm = new ScriptedLlm().ThenAnswer("ok").ThenAnswer("ok");
            var context = repo.Context();
            var next = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()), context, new SystemPromptBuilder(repo.Root, new NexaConfig(), "")) { Example = examples };
            await Ask(next, "주문에 배송비 필드 추가");
            Assert.Equal("[note] " + note, llm.Requests[0].Messages.Reverse().Skip(1).First().Content);
            Assert.Equal(1, context.Stats[AgentStats.RequestExample]);
            await Ask(next, "주문에 할인 필드가 왜 있어?");
            Assert.Equal(1, context.Stats[AgentStats.RequestExample]);

            // An evaluation task never sees its own solution.
            File.WriteAllText(Path.Combine(folder, "s1.json"), "{}");
            var eval = Path.Combine(repo.Root, "eval");
            Directory.CreateDirectory(eval);
            var other = Create(repo, new ScriptedLlm().ThenCall("read", new { path = "A.cs" }).ThenCall("write", new { path = "A.cs", content = "class A { int fee; }\n" }).ThenAnswer("Added."));
            File.Delete(Path.Combine(folder, "s1.jsonl"));
            File.Delete(Path.Combine(folder, "s1.sub-1.jsonl"));
            await Ask(other.Agent, "주문에 배송비 필드 추가");
            EvalRunner.KeepTranscript(eval, repo.Root, "fee");
            var kept = new SimilarExample(Path.Combine(eval, "trajectories"), "x");
            Assert.Null(kept.For("주문에 배송비 필드 추가"));
            Assert.NotNull(kept.For("주문에 배송비 필드 하나 추가"));
        }

        [Fact]
        public void A_transcript_without_marks_gives_nothing()
        {
            using var repo = new TempRepo();
            repo.Write("old.jsonl", "{\"role\":\"user\",\"content\":\"hi\"}\n{\"role\":\"assistant\",\"content\":\"hello\"}\n");
            Assert.Empty(Trajectories.Read(repo.Path_("old.jsonl")));
        }

        [Fact]
        public void A_check_counts_only_for_the_code_as_it_is_now()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            var state = context.Verification;
            void Change(string path)
            {
                context.Backups.Save(repo.Path_(path));
                repo.Write(path, "x" + context.Backups.Version);
                context.Backups.Written(repo.Path_(path));
            }

            void Record(CheckOutcome outcome, bool test) =>
                state.Record(new CheckJob { IsDefaultTarget = true, IsTest = test, Display = "x" }, new CheckReport(outcome, "") { Tests = test && outcome == CheckOutcome.Passed ? new TestRunSummary { Total = 1, Passed = 1 } : null }, context.Backups.Version);

            Assert.Null(state.Verified(context.Backups));
            Change("A.cs");
            Record(CheckOutcome.Passed, false);
            Assert.Equal("build", state.Verified(context.Backups));
            Record(CheckOutcome.Passed, true);
            Assert.Equal("test", state.Verified(context.Backups));
            Change("notes.md");
            Assert.Equal("test", state.Verified(context.Backups));
            Change("A.cs");
            Assert.Null(state.Verified(context.Backups));
            Record(CheckOutcome.Failed, true);
            Record(CheckOutcome.Passed, false);
            Assert.Null(state.Verified(context.Backups)); // it builds, but a test fails
        }
    }
}
