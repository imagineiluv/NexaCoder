using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A request that says how many things the tests are to check, and fewer tests.</summary>
    public class AskedTestsTests
    {
        [Theory]
        [InlineData("Pay의 단위 테스트를 추가해 주세요. 두 가지를 확인해야 합니다: 취소된 주문은 결제할 수 없다, 결제가 실패하면 금액이 그대로다.", 2)]
        [InlineData("빈 값, 음수, 최댓값 세 경우의 테스트를 작성해 주세요.", 3)]
        [InlineData("Calc 테스트를 4개 추가해 주세요.", 4)]
        [InlineData("Add 3 tests for Calc.", 3)]
        [InlineData("Write unit tests for Pay that check two things: the status and the total.", 2)]
        [InlineData("Write tests for these three edge cases of Parse.", 3)]
        [InlineData("Calc의 테스트를 추가해 주세요.", null)]
        [InlineData("주문이 두 개일 때의 합계 테스트를 추가해 주세요.", null)] // two orders, not two tests
        [InlineData("버튼 두 개를 추가해 주세요.", null)]
        [InlineData("두 가지 방법 중 하나로 Calc 테스트를 추가해 주세요.", 2)] // seldom, and it costs one question
        [InlineData("두 가지 중 하나를 확인하는 테스트를 추가해 주세요.", null)]
        [InlineData("두 가지를 고쳐 주세요: 합계가 틀리고, 버튼이 안 됩니다.", null)] // a bug
        [InlineData("테스트를 두 개 추가해 주세요. 세 가지 경우를 봅니다.", null)] // which of them?
        public void How_many(string request, int? expected) => Assert.Equal(expected, AskedTests.Asked(request));

        const string Before = "public class CalcTests\n{\n    [Fact]\n    public void Adds() { }\n}\n";

        [Theory]
        [InlineData("    [Fact]\n    public void Zero() { }\n", "Zero", 1)]
        [InlineData("    [Fact]\n    public async Task Zero() { }\n\n    [Test, Category(\"x\")]\n    public void One() { }\n", "Zero,One", 2)]
        [InlineData("    [Theory]\n    [InlineData(1)]\n    [InlineData(new[] { 2 })]\n    public void Rows(object n) { }\n", "Rows", 2)]
        [InlineData("    static int Helper() => 1;\n    // [Fact]\n    // public void Off() { }\n", "", 0)]
        [InlineData("    [Theory]\n    [MemberData(nameof(All))]\n    public void Rows(int n) { }\n", null, 0)]
        public void What_was_added(string added, string? names, int cases)
        {
            using var repo = new TempRepo();
            repo.Write("before.cs", Before);
            repo.Write("now.cs", Before.Replace("}\n}\n", "}\n\n" + added + "}\n"));
            var result = AskedTests.Added(new[] { new ChangedFile(System.IO.Path.Combine(repo.Root, "now.cs"), System.IO.Path.Combine(repo.Root, "before.cs"), new[] { 1 }) });
            Assert.Equal(names, result is { } r ? string.Join(",", r.Names) : null);
            Assert.Equal(cases, result?.Cases ?? 0);
        }

        const string OneTest = "public class PayTests\n{\n    [Fact]\n    public void Cancelled() { }\n}\n";
        const string TwoTests = "public class PayTests\n{\n    [Fact]\n    public void Cancelled() { }\n\n    [Fact]\n    public void Failed() { }\n}\n";

        [Theory]
        [InlineData("Pay 테스트를 추가해 주세요. 두 가지를 확인합니다: 취소, 실패.", OneTest, true)]
        [InlineData("Pay 테스트를 추가해 주세요. 두 가지를 확인합니다: 취소, 실패.", TwoTests, false)]
        [InlineData("Pay 테스트를 추가해 주세요.", OneTest, false)]
        public async Task The_missing_ones_are_asked_for_once(string request, string content, bool asked)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenCall("write", new { path = "tests/PayTests.cs", content }).ThenAnswer("Both are checked.");
            if (asked) llm.ThenAnswer("It is one test for both.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), context, new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(asked ? "It is one test for both." : "Both are checked.", result.FinalText);
            Assert.Equal(asked ? 1 : 0, context.Stats[AgentStats.NudgeFewTests]);
            if (!asked) return;
            Assert.StartsWith("[note] The request names 2 things that the tests are to check. You added 1 test: Cancelled. Read the request again", llm.Requests[2].Messages.Last().Content);
            Assert.True(llm.Requests[2].RequireTool);
        }

        [Fact]
        public async Task A_file_that_was_not_read_is_not_written_and_its_new_names_are_told()
        {
            using var repo = new TempRepo();
            repo.Write("tests/PayTests.cs", OneTest);
            var result = await new WriteTool().Run(repo.Context(), new { path = "tests/PayTests.cs", content = TwoTests });
            Assert.True(result.IsError);
            Assert.StartsWith("ERROR: Nothing was changed: you did not read tests/PayTests.cs. This is what it has now, you need not read it:\ntests/PayTests.cs (lines 1-", result.Output);
            Assert.EndsWith("\nAdd with edit what it does not have, all of it: Failed. Leave the rest of the file as it is.", result.Output);
            Assert.Equal(OneTest, repo.Read("tests/PayTests.cs"));

            repo.Write("notes.txt", "a\n");
            Assert.EndsWith("    1| a\nCompare your code with it. Keep what has to stay, correct your call where it is wrong, and send it again.", (await new WriteTool().Run(repo.Context(), new { path = "notes.txt", content = "b" })).Output);
        }
    }
}
