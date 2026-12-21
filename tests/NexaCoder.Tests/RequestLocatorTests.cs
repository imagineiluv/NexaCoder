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
        public async Task Nothing_is_said_when_nothing_matches_or_reading_needs_approval()
        {
            using var repo = Repo();
            Assert.Null(await LocateAsync(repo.Context(), "CustomerService 클래스를 새로 만들어 줘"));
            Assert.Null(await LocateAsync(repo.Context(), "Add 하나만 고쳐 줘"));
            Assert.Null(await LocateAsync(repo.Context(autoApprove: false, rules: new[] { new PermissionRule("read", "**", PermissionEffect.Ask) }), "OrderService 고쳐 줘"));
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
            var llm = new ScriptedLlm().ThenAnswer("ok");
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
