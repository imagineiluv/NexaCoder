using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What a request tells to remove or to move has to be gone at the end; nothing else notices when it is not.</summary>
    public class AskedRemovalTests
    {
        [Theory]
        [InlineData("주문 합계를 계산하는 OrderService.Total(order) 메서드를 없애고, Order 클래스의 읽기 전용 속성 `decimal Total`로 옮겨 주세요.", "OrderService.Total")]
        [InlineData("OrderService의 Total을 삭제해 주세요", "OrderService.Total")]
        [InlineData("OrderService 클래스의 Total 메서드는 이제 제거해 줘", "OrderService.Total")]
        [InlineData("`LegacyExport` 클래스를 완전히 지워 주세요", "LegacyExport")]
        [InlineData("Total 메서드를 OrderService에서 빼고 Order에 추가해 주세요", "Total")]
        [InlineData("- 사용하지 않는 OldTotal 제거\n- OldTotal을 제거\n", "OldTotal")]
        [InlineData("OrderService.Total을 Order 클래스로 옮겨 주세요", "OrderService.Total>")]
        [InlineData("Remove OrderService.Total and use Order.Total everywhere.", "OrderService.Total")]
        [InlineData("Add a property Order.Total, then delete the old method `OrderService.Total(Order)`.", "OrderService.Total")]
        [InlineData("Move OrderService.Total to the class Order.", "OrderService.Total>")]
        [InlineData("Customer를 삭제하는 메서드를 추가해 주세요", "")]
        [InlineData("Customer를 삭제해 주는 메서드를 추가해 주세요", "")]
        [InlineData("Customer를 삭제하면 주문도 함께 지워지게 해 주세요", "")]
        [InlineData("Total은 지우지 마세요", "")]
        [InlineData("Cancel 버튼을 없애 주세요", "")]
        [InlineData("Note를 목록에서 제거하는 기능", "")]
        [InlineData("계산을 OrderService로 옮겨 주세요", "")]
        [InlineData("Add a method to delete Customer.", "")]
        [InlineData("Don't remove OrderService.Total.", "")]
        [InlineData("Remove the Cancel button.", "")]
        public void The_names_that_have_to_go(string request, string names) =>
            Assert.Equal(names, string.Join(",", AskedRemoval.Names(request).Select(n => n.Name + (n.Moved ? ">" : ""))));

        const string Service = "namespace Shop\n{\n    public class OrderService\n    {\n        public decimal Total(Order order) => order.Price;\n\n        public decimal Tax(Order order) => Total(order) / 10;\n    }\n}\n";
        const string Order = "namespace Shop\n{\n    public class Order\n    {\n        public decimal Price { get; set; }\n    }\n}\n";
        const string Added = "        public decimal Price { get; set; }\n\n        public decimal Total => Price;\n";

        [Theory]
        [InlineData("OrderService.Total 메서드를 없애고 Order의 속성으로 옮겨 주세요", false, true)]
        [InlineData("OrderService.Total 메서드를 없애고 Order의 속성으로 옮겨 주세요", true, false)]
        [InlineData("Total을 Order 클래스로 옮겨 주세요", false, true)] // the new one is not the one that had to go
        [InlineData("Total을 Order 클래스로 옮겨 주세요", true, false)]
        [InlineData("Order에 Total 속성을 추가해 주세요", false, false)]
        [InlineData("OrderService.Sum 메서드를 없애 주세요", false, false)] // not there
        public async Task The_review_says_what_is_still_there(string request, bool removed, bool found)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/OrderService.cs", Service);
            repo.Write("Shop/Order.cs", Order);
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            await new ReadTool().Run(context, new { path = "Shop/OrderService.cs" });
            await new ReadTool().Run(context, new { path = "Shop/Order.cs" });
            var llm = new ScriptedLlm().ThenCall("edit", new { path = "Shop/Order.cs", old_string = "        public decimal Price { get; set; }\n", new_string = Added });
            if (removed) llm.ThenCall("edit", new { path = "Shop/OrderService.cs", old_string = "        public decimal Total(Order order) => order.Price;\n\n        public decimal Tax(Order order) => Total(order) / 10;\n", new_string = "        public decimal Tax(Order order) => order.Total / 10;\n" });
            llm.ThenAnswer("Total을 제거했습니다.").ThenAnswer("OK").ThenAnswer("OK").ThenAnswer("OK");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""))
            {
                CheckRemoved = (input, files, token) => AskedRemoval.FindAsync(context, input, files, token),
            };

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(!removed, repo.Read("Shop/OrderService.cs") == Service);
            var review = llm.Requests.SelectMany(r => r.Messages).FirstOrDefault(m => m.Content?.StartsWith("[review]") == true)?.Content ?? "";
            Assert.Equal(found, review.Contains("OrderService.Total, and Shop/OrderService.cs still has it, line 5. First change everything that uses it (find_references with name \"OrderService.Total\""));
            Assert.Equal(found ? 1 : 0, context.Stats[AgentStats.ReviewNotRemoved]);
        }
    }
}
