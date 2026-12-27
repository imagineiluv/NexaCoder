using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The code a request names is looked up before the model starts.</summary>
    public class RequestLocatorTests
    {
        static TempRepo Repo()
        {
            var repo = new TempRepo();
            repo.Write("src/OrderService.cs", "namespace Shop\n{\n    public class OrderService\n    {\n        public OrderService() { }\n        public void Submit(Order order)\n        {\n        }\n    }\n}\n");
            repo.Write("src/Order.cs", "class Order\n{\n    int _total;\n    public void Add(int x) { }\n    public void Submit() { }\n}\n");
            repo.Write("web/app.config", "<x/>");
            return repo;
        }

        static Task<string?> LocateAsync(ToolContext context, string request) => new RequestLocator(context, new SymbolIndex()).LocateAsync(request, CancellationToken.None);

        [Theory]
        [InlineData("OrderService.Submit이 두 번 호출돼요", "OrderService.Submit")]
        [InlineData("Fix OrderService, then OrderService.Submit.", "OrderService.Submit")]
        [InlineData("`Submit`에 로그 추가", "Submit")]
        [InlineData("TryGetValue를 써 줘 (System.IO.Path 말고)", "TryGetValue")]
        [InlineData("add a null check to _total", "_total")]
        [InlineData("run dotnet build and fix it, see https://example.com/a/FooBar", "")]
        [InlineData("@OrderService 봐 줘", "")]
        public void Names_are_taken_from_the_request(string request, string expected) =>
            Assert.Equal(expected, string.Join(",", RequestLocator.Extract(request).Names.Where(n => n.Sure).Select(n => n.Name)));

        [Fact]
        public async Task Places_and_signatures_are_listed_without_code()
        {
            using var repo = Repo();
            var note = await LocateAsync(repo.Context(), "OrderService.Submit이랑 app.config, 그리고 Order 좀 고쳐 줘. Add logging.");

            Assert.NotNull(note);
            var lines = note!.Split('\n').Skip(1).ToArray();
            Assert.Equal(new[]
            {
                "- web/app.config",
                "- src/OrderService.cs:6-8  public void Submit(Order order)   (in Shop.OrderService)",
                "- src/Order.cs:1-6  class Order",
            }, lines);
        }

        [Fact]
        public async Task The_map_starts_at_the_request_and_follows_what_uses_what()
        {
            using var repo = new TempRepo();
            repo.Write("src/OrderService.cs", "public class OrderService\n{\n    readonly StockLedger _stock;\n    public void Submit(int id) { _stock.Take(id); }\n    private void Log() { }\n}\n");
            repo.Write("src/StockLedger.cs", "public class StockLedger\n{\n    public void Take(int id) { new LedgerStore(); }\n}\n");
            repo.Write("src/LedgerStore.cs", "public class LedgerStore { }\n");
            repo.Write("src/OrderPage.cs", "public class OrderPage\n{\n    OrderService _s;\n}\n");
            repo.Write("tests/OrderServiceTests.cs", "public class OrderServiceTests\n{\n    OrderService _s;\n}\n");
            for (int i = 0; i < 25; i++) repo.Write($"src/Other{i}.cs", $"public class Other{(char)('A' + i)} {{ Other{(char)('A' + (i + 1) % 25)} next; }}\n");
            var context = repo.Context();
            context.Config.Agent.RequestMapChars = 1000;
            var locator = new RequestLocator(context, new SymbolIndex());

            var note = await locator.LocateAsync("OrderService.Submit이 재고를 두 번 빼요", CancellationToken.None);
            var map = note!.Substring(note.IndexOf("\n\n", StringComparison.Ordinal) + 2).Split('\n').Skip(1).ToList();
            Assert.Equal("- src/OrderService.cs: class OrderService (Submit)", map[0]);
            Assert.Equal(new[] { "src/LedgerStore.cs", "src/OrderPage.cs", "src/OrderService.cs", "src/StockLedger.cs", "tests/OrderServiceTests.cs" }, map.Select(l => l.Split(':')[0].Substring(2)).OrderBy(p => p, StringComparer.Ordinal));
            Assert.True(map.FindIndex(l => l.Contains("StockLedger")) < map.FindIndex(l => l.Contains("LedgerStore.cs")));
            Assert.Equal(1, context.Stats[AgentStats.RequestMap]);

            // The same again adds nothing; words of the request count too; no hint, no map.
            Assert.DoesNotContain("Files closest", await locator.LocateAsync("OrderService.Submit이 또 이상해요", CancellationToken.None));
            Assert.StartsWith("Files closest to this request", await locator.LocateAsync("the ledger loses items", CancellationToken.None));
            Assert.Null(await locator.LocateAsync("뭔가 이상해요", CancellationToken.None));

            context.Config.Agent.RequestMapChars = null;
            Assert.DoesNotContain("Files closest", await new RequestLocator(context, new SymbolIndex()).LocateAsync("OrderService 고쳐 줘", CancellationToken.None));
        }

        /// <summary>"Waiting" is a value of an enum: no type has the word, but the files that use it are where to look.</summary>
        [Fact]
        public async Task Without_a_type_in_the_request_the_map_starts_at_the_members_and_values_it_names()
        {
            using var repo = new TempRepo();
            repo.Write("src/State.cs", "public enum State { Open, Waiting }\n");
            repo.Write("src/Reserver.cs", "public class Reserver\n{\n    public void OnLevel(Ledger l) { if (Current == State.Waiting) Try(); }\n}\n");
            repo.Write("src/Ledger.cs", "public class Ledger\n{\n    public void Receive(int id) { }\n}\n");
            for (int i = 0; i < 25; i++) repo.Write($"src/Other{i}.cs", $"public class Other{(char)('A' + i)} {{ Other{(char)('A' + (i + 1) % 25)} next; }}\n");
            var context = repo.Context();
            context.Config.Agent.RequestMapChars = 1000;

            var note = await new RequestLocator(context, new SymbolIndex()).LocateAsync("소문자로 receive 하면 주문이 계속 Waiting에 머뭅니다", CancellationToken.None);

            Assert.Equal(new[] { "src/Ledger.cs", "src/Reserver.cs", "src/State.cs" }, note!.Split('\n').Skip(1).Select(l => l.Split(':')[0].Substring(2)).OrderBy(p => p, StringComparer.Ordinal));
        }

        [Fact]
        public async Task Nothing_is_said_when_nothing_matches_or_reading_needs_approval()
        {
            using var repo = Repo();
            Assert.Null(await LocateAsync(repo.Context(), "CustomerService 클래스를 새로 만들어 줘"));
            Assert.Null(await LocateAsync(repo.Context(), "Add 하나만 고쳐 줘"));
            Assert.Null(await LocateAsync(repo.Context(autoApprove: false, rules: new[] { new PermissionRule("read", "**", PermissionEffect.Ask) }), "OrderService 고쳐 줘"));
        }

        const string Test = "public class {0}\n{{\n    [Fact]\n    public void Works()\n    {{\n        // {1}\n    }}\n}}\n";

        static TempRepo RepoWithTests()
        {
            var repo = Repo();
            repo.Write("src/CustomerService.cs", "class CustomerService\n{\n    public void Record(int amount) { }\n}\n");
            repo.Write("tests/Shop.Tests/OrderServiceTests.cs", string.Format(Test, "OrderServiceTests", new string('x', 900)));
            repo.Write("tests/Shop.Tests/LedgerTests.cs", string.Format(Test, "LedgerTests", new string('x', 400)));
            repo.Write("tests/Shop.Tests/SmokeTests.cs", string.Format(Test, "SmokeTests", ""));
            repo.Write("tests/Shop.Tests/Fake.cs", "class Fake { }\n");
            return repo;
        }

        const string NewFile = "- there are no tests of CustomerService yet: write them into a new file tests/Shop.Tests/CustomerServiceTests.cs, class CustomerServiceTests, in the style of tests/Shop.Tests/LedgerTests.cs";
        const string OldFile = "- tests/Shop.Tests/OrderServiceTests.cs:1-8  the tests of OrderService: yours belong there";

        [Theory]
        [InlineData("CustomerService에 대한 단위 테스트를 추가해 주세요.", NewFile)]
        [InlineData("Add unit tests for CustomerService.Record, please.", NewFile)]
        [InlineData("OrderService.Submit의 단위 테스트를 tests/Shop.Tests에 추가해 주세요.", OldFile)]
        // Next to a new method only what is there: the name may be one of a parameter.
        [InlineData("OrderService에 Cancel 메서드를 추가해 주세요. CustomerService도 부릅니다. 테스트도 추가해 주세요.", OldFile)]
        [InlineData("CustomerService에 Refund 메서드를 추가해 주세요. 테스트도 추가해 주세요.", "")]
        // No tests are asked for.
        [InlineData("CustomerService와 OrderService가 하는 일을 알려 주세요.", "")]
        [InlineData("OrderService.Submit을 고쳐 주세요. 테스트는 추가하지 마세요.", "")]
        public async Task A_request_for_tests_is_told_where_they_go(string request, string expected)
        {
            using var repo = RepoWithTests();
            var note = await LocateAsync(repo.Context(), request);
            Assert.Equal(expected, string.Join("\n", note!.Split('\n').Where(l => l.Contains("tests of"))));
        }

        [Fact]
        public async Task The_folder_of_the_request_decides_between_two_with_tests()
        {
            using var repo = RepoWithTests();
            repo.Write("tests/Slow.Tests/LoadTest.cs", string.Format(Test, "LoadTest", new string('x', 400)));

            Assert.DoesNotContain("tests of", await LocateAsync(repo.Context(), "CustomerService에 대한 단위 테스트를 추가해 주세요."));
            Assert.Contains(NewFile, await LocateAsync(repo.Context(), "CustomerService에 대한 단위 테스트를 tests/Shop.Tests에 추가해 주세요."));
            Assert.Contains("new file tests/Slow.Tests/CustomerServiceTest.cs, class CustomerServiceTest,", await LocateAsync(repo.Context(), @"Add tests for CustomerService to tests\Slow.Tests."));
        }

        [Fact]
        public async Task Long_lists_are_cut()
        {
            using var repo = Repo();
            for (int i = 0; i < 40; i++) repo.Write($"src/Part{i}.cs", "class Holder" + i + " { void DoTheWork(" + string.Join(", ", Enumerable.Range(0, 20).Select(p => "string parameterNumber" + p)) + ") { } }");

            var note = await LocateAsync(repo.Context(), "DoTheWork " + string.Join(" ", Enumerable.Range(0, 40).Select(i => "Holder" + i)));

            Assert.Contains("... and 37 more named DoTheWork; find_symbol lists them", note);
            Assert.True(TokenEstimator.Estimate(note!) <= 850);
        }

        [Fact]
        public async Task Small_read_only_questions_receive_permission_checked_source_evidence()
        {
            using var repo = new TempRepo();
            repo.Write("src/FeePolicy.cs", "public class FeePolicy { public decimal Discount(string grade) { return Settings.Number(\"fee.discount.\" + grade); } }");
            repo.Write("src/Defaults.cs", "public class Defaults { public const string Gold = \"fee.discount.gold=4\"; }");
            repo.Write("src/Settings.cs", "public class Settings { public static string Key(string key) => \"APP_\" + key.Replace('.', '_').ToUpperInvariant(); }");
            repo.Write("src/PrivateFee.cs", "public class PrivateFee { public string Discount = \"DO_NOT_EXPOSE_FIXTURE_SECRET\"; }");
            var config = new NexaConfig();
            config.Agent.Profile = "small";
            var rules = new[] { new PermissionRule("read", "src/PrivateFee.cs", PermissionEffect.Deny) };
            var context = repo.Context(config: config, rules: rules);
            var note = await LocateAsync(context, "Gold 등급 할인율 기본값이 얼마이고 환경 변수를 어떻게 설정하나요? 코드를 고치지 마세요.");
            Assert.Contains("Source evidence from this repository", note);
            Assert.Contains("return Settings.Number", note);
            Assert.Contains("fee.discount.gold=4", note);
            Assert.Contains("APP_", note);
            Assert.DoesNotContain("DO_NOT_EXPOSE_FIXTURE_SECRET", note);
            Assert.True(TokenEstimator.Estimate(note!) < 1800);
            Assert.DoesNotContain("Source evidence from this repository", await LocateAsync(context, "FeePolicy 코드를 고쳐 주세요") ?? "");
        }

        [Fact]
        public async Task Source_evidence_follows_connected_event_handlers_not_only_keyword_matches()
        {
            using var repo = new TempRepo();
            repo.Write("src/Input.cs", "public class Input { public void Poll() { Bus.Publish(new SampleArrived(9)); } }");
            repo.Write("src/Monitor.cs", "public class Monitor { public void OnSampleArrived(SampleArrived sample) { if (sample.Value > 8) Bus.Publish(new ThresholdExceeded()); } }");
            repo.Write("src/VibrationAlert.cs", "public class VibrationAlert { public void OnThresholdExceeded(ThresholdExceeded issue) { Mail.Send(\"shutdown\"); } }");
            repo.Write("src/Events.cs", "public record SampleArrived(int Value); public record ThresholdExceeded;");
            for (int i = 0; i < 8; i++) repo.Write($"src/VibrationAlertSetting{i}.cs", $"public class VibrationAlertSetting{i} {{ public string Email = \"vibration sensor shutdown notification threshold configuration\"; }}");
            var config = new NexaConfig(); config.Agent.Profile = "small";
            var note = await LocateAsync(repo.Context(config: config), "When a vibration sensor triggers a shutdown alert, how does the event get to the email? Which threshold configuration controls it? Do not edit any code.");
            Assert.Contains("Bus.Publish(new SampleArrived(9))", note);
            Assert.Contains("Bus.Publish(new ThresholdExceeded())", note);
            Assert.Contains("Mail.Send(\"shutdown\")", note);
        }

        [Fact]
        public async Task Source_evidence_keeps_upstream_publishers_with_many_sibling_subscribers()
        {
            using var repo = new TempRepo();
            repo.Write("src/DeviceInput.cs", "public class DeviceInput { public void Poll() { Bus.Publish(new SignalChanged(9)); } }");
            repo.Write("src/SignalAlert.cs", "public class SignalAlert { public void OnSignalChanged(SignalChanged signal) { Mail.Send(\"device alert\"); } }");
            repo.Write("src/Events.cs", "public record SignalChanged(int Value);");
            for (int i = 0; i < 8; i++) repo.Write($"src/SignalAlertObserver{i}.cs", $"public class SignalAlertObserver{i} {{ public void OnSignalChanged(SignalChanged eventData) {{ Log(\"device signal event alert email\"); }} }}");
            var config = new NexaConfig(); config.Agent.Profile = "small";
            var note = await LocateAsync(repo.Context(config: config), "How does the device signal event reach the alert email? Do not edit any code.");
            Assert.Contains("Bus.Publish(new SignalChanged(9))", note);
        }

        [Fact]
        public async Task Source_evidence_derives_exact_literal_environment_key_and_preserves_independent_guards()
        {
            using var repo = new TempRepo();
            repo.Write("src/Infrastructure/Configuration/Defaults/ApprovedProductConfiguration/Defaults.cs", "public class Defaults { public static Dictionary<string,string> Values = new() { [\"quota.limit.gold\"] = \"500\", [\"quota.limit.basic\"] = \"50\", [\"quota.limit.default\"] = \"20\", [\"quota.limit.silver\"] = \"100\" }; }");
            repo.Write("src/Infrastructure/Configuration/Environment/ApprovedRuntimeSettings/Settings.cs", "public class Settings { public string Find(string key) { var env = \"APP_\" + key.Replace('.', '_').ToUpperInvariant(); return Environment.GetEnvironmentVariable(env); } }");
            repo.Write("src/Domain/Customer/Policy/QuotaPolicy.cs", "public class QuotaPolicy { public int Limit(Customer c) { if (c.DueDays > 21) return 0; if (c.HasAgreement) return 5; return 500; } }");
            var config = new NexaConfig(); config.Agent.Profile = "small";
            var note = await LocateAsync(repo.Context(config: config), "Gold quota limit이 언제 0이 되나요? 어떤 환경 변수로 변경할 수 있나요? 코드는 고치지 마세요.");
            Assert.Contains("APP_QUOTA_LIMIT_GOLD", note);
            Assert.Contains("QuotaPolicy.Limit", note);
            Assert.Contains("c.DueDays > 21", note);
            Assert.True(note!.IndexOf("QuotaPolicy.Limit", StringComparison.Ordinal) < note.IndexOf("Literal transform", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_missing_required_source_fact_gets_one_correction_not_an_unearned_success(bool correct)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig(); config.Agent.Profile = "small"; config.Build.Verify = "off";
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenAnswer("It becomes zero when overdue.")
                .ThenAnswer(correct ? "QuotaPolicy.Limit: if (c.DueDays > 21) returns 0. APP_QUOTA_LIMIT_GOLD is the environment key." : "It becomes zero when overdue.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""))
            {
                Locate = (_, _) => Task.FromResult<string?>("Source evidence from this repository:\nLiteral source facts (not runtime values; preserve exact operators and names):\n- QuotaPolicy.Limit (src/QuotaPolicy.cs:5): if (c.DueDays > 21) returns 0; this is a separate early-return guard, in source order.\n- Literal transform at src/Settings.cs:7, applied to quota.limit.gold (src/Defaults.cs:5): APP_QUOTA_LIMIT_GOLD (key name only)."),
            };
            var result = await agent.RunAsync("Where is the limit set, when does it return zero and which environment variable controls it? Do not edit any code.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(2, llm.Requests.Count);
            Assert.Equal(correct ? AgentStopReason.Completed : AgentStopReason.Error, result.Reason);
        }

        [Fact]
        public async Task The_note_goes_just_before_the_request()
        {
            using var repo = Repo();
            var context = repo.Context();
            var llm = new ScriptedLlm().ThenCall("read", new { path = "src/OrderService.cs" }).ThenAnswer("ok");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""))
            {
                Locate = new RequestLocator(context, new SymbolIndex()).LocateAsync,
            };

            await agent.RunAsync("explain OrderService", NullAgentObserver.Instance, CancellationToken.None);

            var sent = llm.Requests[0].Messages;
            Assert.Equal("explain OrderService", sent[2].Content);
            Assert.StartsWith("[note] Names in the request", sent[1].Content);
            Assert.Equal(MessageKind.Note, sent[1].Kind);
            Assert.Equal(1, context.Stats[AgentStats.RequestLocated]);
        }
    }
}
