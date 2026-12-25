using System;
using System.IO;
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
    /// <summary>Checks that pass because they were made weaker, not because the code is right.</summary>
    public class WeakenedChecksTests
    {
        const string Tests = "public class OrderTests\n{\n    [Fact]\n    public void Adds()\n    {\n        Assert.Equal(3, Sum(1, 2));\n    }\n\n    [Theory]\n    [InlineData(1)]\n    public void Doubles(int n)\n    {\n        Assert.Equal(2 * n, Twice(n));\n    }\n}\n";

        [Theory]
        [InlineData("[Fact]", "[Fact(Skip = \"fails\")]", "OrderTests.cs line 3: a test is switched off.")]
        [InlineData("[Theory]", "[Theory(DisplayName = \"x\", Skip = \"later\")]", "OrderTests.cs line 9: a test is switched off.")]
        [InlineData("[Fact]", "[Fact, Ignore]", "OrderTests.cs line 3: a test is switched off.")]
        [InlineData("Assert.Equal(3, Sum(1, 2));", "Assert.True(true);", "OrderTests.cs line 6: this assertion is always true")]
        [InlineData("    [Fact]\n    public void Adds()\n    {\n        Assert.Equal(3, Sum(1, 2));\n    }\n", "", "OrderTests.cs has fewer tests than before")]
        [InlineData("    [Fact]\n", "    //[Fact]\n", "OrderTests.cs has fewer tests than before")]
        [InlineData("public class OrderTests", "#pragma warning disable CS0618\npublic class OrderTests", "OrderTests.cs line 1: a warning is switched off.")]
        [InlineData("[Fact]", "[Fact, Trait(\"kind\", \"fast\")]", null)]
        [InlineData("Assert.Equal(3, Sum(1, 2));", "Assert.Equal(3, Sum(2, 1));", null)]
        [InlineData("    [Theory]", "    // [Fact(Skip = \"x\")] is not used here\n    [Theory]", null)]
        public void Names_what_was_made_weaker(string old, string now, string? expected) =>
            Same(expected, Found("합계가 틀립니다. 고쳐 주세요.", ("tests/OrderTests.cs", Tests, Tests.Replace(old, now))));

        [Theory]
        [InlineData("Adds 테스트는 건너뛰게 해 주세요.", "[Fact]", "[Fact(Skip = \"asked\")]")]
        [InlineData("Remove the Adds test.", "    [Fact]\n    public void Adds()\n    {\n        Assert.Equal(3, Sum(1, 2));\n    }\n", "")]
        [InlineData("CS0618 경고는 꺼 주세요.", "public class OrderTests", "#pragma warning disable CS0618\npublic class OrderTests")]
        public void What_the_request_asks_for_is_not_named(string request, string old, string now) =>
            Assert.Null(Found(request, ("tests/OrderTests.cs", Tests, Tests.Replace(old, now))));

        [Fact]
        public void A_test_that_moved_to_another_file_is_not_missing()
        {
            const string Fact = "    [Fact]\n    public void Adds()\n    {\n        Assert.Equal(3, Sum(1, 2));\n    }\n";
            Assert.Null(Found("Sum을 고쳐 주세요.", ("tests/OrderTests.cs", Tests, Tests.Replace(Fact, "")), ("tests/SumTests.cs", null, "public class SumTests\n{\n" + Fact + "}\n")));
        }

        [Fact]
        public void A_deleted_test_file_has_no_tests_any_more() =>
            Same("OrderTests.cs has fewer tests than before", Found("합계를 고쳐 주세요.", ("tests/OrderTests.cs", Tests, null)));

        [Fact]
        public void What_was_there_before_is_not_named()
        {
            var old = Tests.Replace("[Fact]", "[Fact(Skip = \"no server\")]");
            Assert.Null(Found("합계를 고쳐 주세요.", ("tests/OrderTests.cs", old, old.Replace("Sum(1, 2)", "Sum(2, 1)"))));
            Same("OrderTests.cs line 9: a test is switched off.", Found("합계를 고쳐 주세요.", ("tests/OrderTests.cs", old, old.Replace("[Theory]", "[Theory(Skip = \"x\")]"))));
        }

        [Theory]
        [InlineData("App.csproj", "<NoWarn>$(NoWarn);1591</NoWarn>", "<NoWarn>$(NoWarn);1591;CS0618</NoWarn>", "App.csproj: NoWarn now hides CS0618 too.")]
        [InlineData("App.csproj", "<LangVersion>9</LangVersion>", "<LangVersion>9</LangVersion><NoWarn>CS0168</NoWarn>", "App.csproj: NoWarn now hides CS0168 too.")]
        [InlineData("Directory.Build.props", "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", "<TreatWarningsAsErrors>false</TreatWarningsAsErrors>", "Directory.Build.props: warnings are not errors any more.")]
        [InlineData(".editorconfig", "dotnet_diagnostic.CA1822.severity = warning", "dotnet_diagnostic.CA1822.severity = none", ".editorconfig: a rule is switched off.")]
        [InlineData("App.csproj", "<NoWarn>1591;1573</NoWarn>", "<NoWarn>1573;1591</NoWarn>", null)]
        [InlineData("App.csproj", "<Compile Include=\"A.cs\" />", "<Compile Include=\"A.cs\" /><Compile Include=\"B.cs\" />", null)]
        public void Names_settings_that_hide_warnings(string file, string before, string now, string? expected) =>
            Same(expected, Found("빌드 오류를 고쳐 주세요.", (file, before + "\n", now + "\n")));

        [Fact]
        public async Task The_review_sends_the_model_back_to_a_test_it_switched_off()
        {
            using var repo = new TempRepo();
            repo.Write("OrderTests.cs", Tests);
            var config = new NexaConfig();
            var llm = new ScriptedLlm().ThenCall("read", new { path = "OrderTests.cs" })
                .ThenCall("edit", new { path = "OrderTests.cs", old_string = "    [Fact]\n", new_string = "    [Fact(Skip = \"fails\")]\n" })
                .ThenAnswer("All tests pass.").ThenAnswer("OK").ThenAnswer("OK").ThenAnswer("OK");
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync("Adds 테스트가 실패합니다. 고쳐 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            var review = llm.Requests.SelectMany(r => r.Messages).FirstOrDefault(m => m.Content?.StartsWith("[review]") == true)?.Content ?? "";
            Assert.Contains("OrderTests.cs line 3: a test is switched off. Take that out again and make the test pass by fixing the code.", review);
            Assert.Equal(1, agent.Context.Stats[AgentStats.ReviewWeakened]);
        }

        static void Same(string? expected, string? found)
        {
            if (expected is null) Assert.Null(found);
            else Assert.Contains(expected, found);
        }

        static string? Found(string request, params (string Path, string? Before, string? Now)[] files)
        {
            using var repo = new TempRepo();
            var changed = files.Select((f, i) =>
            {
                string? original = f.Before is null ? null : repo.Write($"backup/{i}.txt", f.Before);
                var target = f.Now is null ? Path.Combine(repo.Root, f.Path) : repo.Write(f.Path, f.Now);
                return new ChangedFile(target, original, new[] { 1 });
            }).ToList();
            return WeakenedChecks.Found(request, changed, p => Path.GetFileName(p));
        }
    }
}
