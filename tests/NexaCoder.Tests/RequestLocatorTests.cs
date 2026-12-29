using System;
using System.IO;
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
        public async Task Small_model_request_gets_compiler_bound_overload_call_edges_not_same_name_decoys()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>");
            repo.Write("Shop/Calc.cs", "namespace Shop { public class Calc { public int Add(int a, int b) => a+b; public double Add(double a, double b) => a+b; } public class Other { public int Add(int a,int b)=>a-b; } }");
            repo.Write("Shop/Consumer.cs", "namespace Shop { class Consumer { int IntPath()=>new Calc().Add(1,2); double DoublePath()=>new Calc().Add(1.5,2.5); int OtherPath()=>new Other().Add(1,2); } }");
            var context = repo.Context();
            context.Config.Agent.Profile = "small";
            var locator = new RequestLocator(context, new SymbolIndex()) { CallsTimeLimit = TimeSpan.FromSeconds(60), TimeLimit = TimeSpan.FromSeconds(60) };
            var note = await locator.LocateAsync("Change Shop.Calc.Add", CancellationToken.None);
            Assert.Contains("Compiler-bound call edges", note);
            Assert.Contains("Consumer.IntPath()", note);
            Assert.Contains("Calc.Add(int, int)", note);
            Assert.Contains("Consumer.DoublePath()", note);
            Assert.Contains("Calc.Add(double, double)", note);
            Assert.DoesNotContain("OtherPath()", note);

            // The flow of the code goes with a request to explain it.
            Assert.DoesNotContain("Compiler-bound call edges", await locator.LocateAsync("Explain Shop.Calc.Add", CancellationToken.None));
        }

        [Fact]
        public async Task Compiler_call_hints_can_be_disabled_and_use_fresh_source_on_next_request()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>");
            repo.Write("Shop/Calc.cs", "namespace Shop { public class Calc { public int Add(int a, int b) => a+b; public int Sub(int a,int b)=>a-b; } }");
            repo.Write("Shop/Consumer.cs", "namespace Shop { class Consumer { int Run()=>new Calc().Add(1,2); } }");
            var context = repo.Context();
            context.Config.Agent.Profile = "small";
            context.Config.Agent.SemanticRequestHints = "off";
            var locator = new RequestLocator(context, new SymbolIndex()) { CallsTimeLimit = TimeSpan.FromSeconds(60), TimeLimit = TimeSpan.FromSeconds(60) };
            var note = await locator.LocateAsync("Change Shop.Calc.Add", CancellationToken.None);
            Assert.Contains("Calc.cs", note);
            Assert.DoesNotContain("Compiler-bound call edges", note);
            context.Config.Agent.SemanticRequestHints = "on";
            note = await locator.LocateAsync("Fix Shop.Calc.Add", CancellationToken.None);
            Assert.Contains("Consumer.Run()", note);
            repo.Write("Shop/Consumer.cs", "namespace Shop { class Consumer { int Run()=>new Calc().Sub(1,2); } }");
            File.SetLastWriteTimeUtc(Path.Combine(repo.Root, "Shop", "Consumer.cs"), DateTime.UtcNow.AddSeconds(5));
            note = await locator.LocateAsync("Extend Shop.Calc.Add", CancellationToken.None);
            Assert.DoesNotContain("Compiler-bound call edges", note);
        }

        [Fact]
        public async Task Automatic_location_and_call_hints_do_not_read_or_expose_denied_symbols()
        {
            using var repo = Repo();
            repo.Write("Secret/Hidden.cs", "public class ForbiddenLedger { public string VeryPrivateMethod() => \"sentinel\"; }");
            var context = repo.Context(rules: new[] { new PermissionRule("read", "Secret/**", PermissionEffect.Deny) });
            context.Config.Agent.Profile = "small";
            var note = await LocateAsync(context, "OrderService.Submit, ForbiddenLedger, Secret/Hidden.cs");
            Assert.Contains("OrderService.cs", note);
            Assert.DoesNotContain("Secret/Hidden.cs", note);
            Assert.DoesNotContain("ForbiddenLedger", note);
            Assert.DoesNotContain("Compiler-bound call edges", note);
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
