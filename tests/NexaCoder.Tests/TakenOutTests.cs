using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"고른 주문을 목록과 OrderBook에서 모두 지우고", and nothing calls OrderBook.Remove.</summary>
    public class TakenOutTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        [Theory]
        [InlineData("고른 주문을 목록과 OrderBook에서 모두 지우고, 고른 주문이 없으면 누를 수 없어야 합니다.", "OrderBook: 고른 주문을 목록과 OrderBook에서 모두 지우고")]
        [InlineData("버튼을 추가해 주세요. 누르면 표에서 고른 주문을 `OrderBook`에서 지우고 표를 다시 보여 줍니다.", "OrderBook: 누르면 표에서 고른 주문을 `OrderBook`에서 지우고")]
        [InlineData("OrderBook에서 오래된 주문을 삭제해 주세요.", "OrderBook: OrderBook에서 오래된 주문을 삭제해")]
        [InlineData("Delete the selected order from the list and from OrderBook.", "OrderBook: Delete the selected order from the list and from OrderBook")]
        [InlineData("OrderBook에서는 지우지 마세요.")]
        [InlineData("OrderBook에서 주문을 지우면 합계도 바뀌어야 합니다.")]
        [InlineData("OrderBook에서 지워지는 주문이 없어야 합니다.")]
        [InlineData("Total 메서드를 OrderBook에서 지우고 Order의 속성으로 옮겨 주세요.")]
        [InlineData("Remove the method Total from OrderBook.")]
        [InlineData("Do not delete orders from OrderBook.")]
        [InlineData("OrderBook에서 주문을 찾아 보여 주세요. 목록은 지우고 다시 채웁니다.")]
        public void What_a_request_tells_to_take_out(string request, params string[] expected) =>
            Assert.Equal(expected, TakenOut.Names(request).Select(n => $"{n.Type}: {n.Words}"));

        const string Request = "고른 주문을 목록과 OrderBook에서 모두 지우고, 없으면 누를 수 없어야 합니다.";

        static async Task<string?> In(string member, string keep = "", string field = "", string request = Request, string book = "public bool Remove(string id) => _all.RemoveAll(o => o.Id == id) > 0;")
        {
            using var repo = new TempRepo();
            string Project(string items) => $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>";
            repo.Write("Core/Core.csproj", Project(""));
            repo.Write("Core/OrderBook.cs", "using System.Collections.Generic;\n\nnamespace Desk.Core\n{\n    public class Order { public string Id; }\n    public class OrderBook\n    {\n        readonly List<Order> _all = new List<Order>();\n" +
                "        public IList<Order> Orders => _all;\n        " + book + "\n    }\n    public class Service { readonly OrderBook _b = new OrderBook(); public void Drop(Order o) => _b.Remove(o.Id); }\n}\n");
            repo.Write("App/App.csproj", Project("<ProjectReference Include=\"..\\Core\\Core.csproj\" />"));
            repo.Write("App/Orders.cs", "using System.Collections.Generic;\nusing Desk.Core;\n\nnamespace Desk\n{\n    public class OrdersViewModel\n    {\n        " + field + "\n        readonly Service _service = new Service();\n" +
                "        public List<Order> Orders { get; } = new List<Order>();\n        public Order Selected;\n        public OrdersViewModel(OrderBook book) { Orders.AddRange(book.Orders); " + keep + " }\n" +
                "        void Delete() { Orders.Remove(Selected); " + member + " }\n    }\n}\n");
            repo.Write("App/Other.cs", "namespace Desk { class Other { } }");
            var files = new[] { "App/Orders.cs", "App/Other.cs" }.Select(f => new ChangedFile(repo.Path_(f), null, new[] { 1 })).ToList();
            return await Check.NotTakenOutAsync(repo.Context(), request, files, CancellationToken.None);
        }

        [Fact]
        public async Task A_class_that_keeps_its_order_is_named() => Assert.Equal(
            "The request says \"고른 주문을 목록과 OrderBook에서 모두 지우고\", and the changed code takes nothing out of OrderBook. It has bool OrderBook.Remove(string id) (Core/OrderBook.cs:10). " +
            "The constructor of OrdersViewModel gets one as book and does not keep it: keep it in a field.", await In(""));

        [Fact]
        public async Task With_the_field_that_has_it() => Assert.EndsWith(" OrdersViewModel has one: _book.", await In("", "_book = book;", "readonly OrderBook _book;"));

        [Theory]
        [InlineData("_book.Remove(Selected.Id);")]
        [InlineData("_book.Orders.Remove(Selected);")] // out of its list
        [InlineData("_service.Drop(Selected);")] // by a method of another project
        public async Task What_takes_it_out_is_not(string member) => Assert.Null(await In(member, "_book = book;", "readonly OrderBook _book;"));

        [Fact]
        public async Task Nor_a_class_without_a_way_to_do_it() => Assert.Null(await In("", book: "public void Add(Order o) => _all.Add(o);"));

        [Fact]
        public async Task Nor_what_nobody_asked_for() => Assert.Null(await In("", request: "고른 주문을 목록에서 지우는 버튼을 추가해 주세요."));
    }
}
