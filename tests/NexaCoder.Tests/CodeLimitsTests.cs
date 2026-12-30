using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The values at which code decides, for a request that asks for tests of them.</summary>
    public class CodeLimitsTests
    {
        const string Rates = @"namespace Shop
{
    public class Rates
    {
        public const decimal GoldFrom = 1_000_000m;
        const int Most = 20;
        readonly int _least = 3;
        static int Fee => 2500;

        public string Grade(decimal spent)
        {
            if (spent >= GoldFrom) return ""Gold"";
            return spent < 300000m ? ""Basic"" : ""Silver"";
        }

        public bool Fits(string name, int count)
        {
            for (int i = 0; i < 100; i++) if (name.IndexOf('x') > 0) return false;
            if (name.Length > Most || Lines.Count > 0) return false;
            return _least <= count && (Fee > count) && count.CompareTo(5) < 0 && count < Other.Limit;
        }

        public int Level(int points) => points switch { >= 50 => 2, > 10 => 1, _ => 0 };
    }

    class Other { public const int Limit = 7; public bool Is(int x, int Most) => x > Most; }
}
";

        [Theory]
        [InlineData("Rates", "Grade", "1000000 just below, 300000 just below")]
        [InlineData("Rates", "Fits", "20 just above, 3 just below, 2500 just below, 7 just below")]
        [InlineData("Rates", "Level", "50 just below, 10 just above")]
        [InlineData("Rates", null, "1000000 just below, 300000 just below, 20 just above, 3 just below, 2500 just below, 7 just below, 50 just below, 10 just above")]
        // The parameter hides the constant of that name.
        [InlineData("Other", null, "")]
        [InlineData("Rates", "Nothing", "")]
        public void Finds_the_values_code_compares_with(string type, string? member, string expected)
        {
            var text = type == "Other" ? Rates : Rates.Replace("int Most)", "int most)");
            Assert.Equal(expected, string.Join(", ", CodeLimits.In(text, type, member).Select(l => $"{l.Shown} {l.Beside}")));
        }

        [Theory]
        [InlineData("Rates에 대한 단위 테스트를 추가해 주세요. 등급이 바뀌는 경계 금액을 확인해야 합니다.", true)]
        [InlineData("Add unit tests for Rates that check the limits.", true)]
        [InlineData("Rates에 대한 단위 테스트를 추가해 주세요.", false)]
        [InlineData("Rates의 경계 금액이 얼마인지 알려 주세요.", false)]
        public void Is_for_requests_for_tests_at_limits(string request, bool asked) => Assert.Equal(asked, CodeLimits.AreAsked(request));

        const string Request = "RateTable.Grade에 대한 단위 테스트를 추가해 주세요. 등급이 바뀌는 경계 금액(바로 아래와 정확히 그 금액)을 확인해야 합니다.";
        const string Table = "public class RateTable\n{\n    public const decimal GoldFrom = 1000000m;\n\n    public string Grade(decimal spent) => spent >= GoldFrom ? \"Gold\" : \"Basic\";\n}\n";

        static async Task<string?> MissingAsync(string test)
        {
            using var repo = new TempRepo();
            repo.Write("src/RateTable.cs", Table);
            repo.Write("tests/RateTableTests.cs", "public class RateTableTests\n{\n    [Fact]\n    public void Gold()\n    {\n        " + test + "\n    }\n}\n");
            var files = new List<ChangedFile> { new(repo.Path_("tests/RateTableTests.cs"), null, new[] { 1 }) };
            return await CodeLimits.MissingAsync(repo.Context(), new SymbolIndex(), Request, files, CancellationToken.None);
        }

        [Theory]
        [InlineData("Check(1000m);", "exactly 1000000, and just below it")]
        [InlineData("Check(1_000_000m); // 999999", "just below 1000000")]
        [InlineData("Check(RateTable.GoldFrom);", "just below 1000000")]
        [InlineData("Check(999999.99m);", "exactly 1000000")]
        // Just above says nothing about the side below.
        [InlineData("Check(1000000m); Check(1000001m);", "just below 1000000")]
        public async Task A_limit_without_a_test_is_named(string test, string missing)
        {
            var note = await MissingAsync(test);
            Assert.StartsWith("The request asks for tests at the limits, and tests/RateTableTests.cs has no test with these values:\n", note);
            Assert.Contains($"\n- {missing}: `spent >= GoldFrom` in RateTable.Grade, line 5 of src/RateTable.cs\n", note);
        }

        [Theory]
        [InlineData("Check(1000000m); Check(999999m);")]
        [InlineData("Check(RateTable.GoldFrom); Check(RateTable.GoldFrom - 1);")]
        public async Task Nothing_is_said_when_both_sides_are_tested(string test) => Assert.Null(await MissingAsync(test));

        [Fact]
        public async Task The_model_gets_the_limits_before_it_starts_and_what_is_missing_before_it_ends()
        {
            using var repo = new TempRepo();
            repo.Write("src/RateTable.cs", Table);
            repo.Write("tests/OtherTests.cs", "public class OtherTests\n{\n    // " + new string('x', 400) + "\n}\n");
            var context = repo.Context();
            var index = new SymbolIndex();
            var note = await new RequestLocator(context, index).LocateAsync(Request, CancellationToken.None);
            Assert.EndsWith("\n\nWhere the code of RateTable.Grade (src/RateTable.cs) decides, read from it by NexaCoder:\n" +
                            "- line 5, `spent >= GoldFrom` with GoldFrom = 1000000: test exactly 1000000, and a value just below it", note);

            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "tests/RateTableTests.cs", content = "public class RateTableTests\n{\n    public void Gold() => new RateTable().Grade(1000m);\n}\n" })
                .ThenAnswer("Done.").ThenAnswer("OK").ThenAnswer("OK");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""))
            {
                CheckLimits = (request, files, token) => CodeLimits.MissingAsync(context, index, request, files, token),
            };
            await agent.RunAsync(Request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(1, context.Stats[AgentStats.ReviewLimits]);
            Assert.Contains(llm.Requests.SelectMany(r => r.Messages), m => m.Content is { } text && text.StartsWith("[review]") && text.Contains("- exactly 1000000, and just below it: `spent >= GoldFrom`"));
        }
    }
}
