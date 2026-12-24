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
    /// <summary>A request that asks for an order, and code that does not sort.</summary>
    public class AskedOrderTests
    {
        const string Plain = "class Users { string[] All() => _users.ToArray(); }";

        [Theory]
        [InlineData("사용자 목록을 이름순(대소문자 무시)으로 돌려주는 메서드를 추가해 주세요.", Plain, "이름순")]
        [InlineData("주문을 최신 순으로 보여 주는 화면을 추가해 주세요.", Plain, "최신 순")]
        [InlineData("가입일로 정렬해서 돌려주는 메서드를 만들어 주세요.", Plain, "정렬해")]
        [InlineData("Add a method that returns all users sorted by name.", Plain, "sorted by name")]
        [InlineData("Add a list of the users in alphabetical order.", Plain, "in alphabetical order")]
        [InlineData("사용자를 이름순으로 돌려주는 메서드를 추가해 주세요.", "class Users { string[] All() => _users.OrderBy(u => u).ToArray(); }", null)]
        [InlineData("사용자를 이름순으로 돌려주는 메서드를 추가해 주세요.", "class Users { void All() { var u = Get(); u.Sort(); } }", null)]
        [InlineData("사용자를 이름순으로 돌려주는 메서드를 추가해 주세요.", "class Users { string Sql = \"select * from users order by name\"; }", null)]
        [InlineData("단계를 순서대로 실행하는 메서드를 추가해 주세요.", Plain, null)]
        [InlineData("작업에 우선순위 속성을 추가해 주세요. 단순한 정수면 됩니다.", Plain, null)]
        [InlineData("표의 숫자를 오른쪽 정렬하는 옵션을 추가해 주세요.", Plain, null)]
        [InlineData("Add a method to order by phone number of the customer service.", "class Users { int[] _sorted; }", null)]
        [InlineData("이름순 정렬이 잘못됩니다. 고쳐 주세요.", Plain, null)] // a bug: the order is there, and the cause may be in other code
        public async Task The_review_names_an_order_that_no_changed_code_makes(string request, string code, string? asked)
        {
            using var repo = new TempRepo();
            repo.Write("src/Order.txt", "x");
            var config = new NexaConfig();
            config.Build.Verify = "off";
            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/Users.cs", content = code + "\n" });
            for (int i = 0; i < 4; i++) llm.ThenAnswer("OK");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new WriteTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            var review = llm.Requests.SelectMany(r => r.Messages).FirstOrDefault(m => m.Content?.StartsWith("[review]") == true)?.Content ?? "";
            Assert.Equal(asked is not null, review.Contains($"The request asks for an order (\"{asked}\"), and nothing in src/Users.cs sorts"));
            Assert.Equal(asked is not null ? 1 : 0, agent.Context.Stats[AgentStats.ReviewNoOrder]);
        }
    }
}
