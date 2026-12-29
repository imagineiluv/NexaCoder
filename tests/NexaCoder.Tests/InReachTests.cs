using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"line.Customer" in a loop over the lines of an order: the order next to it has the customer.</summary>
    public class InReachTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Types = "using System.Collections.Generic;\n\nnamespace Shop\n{\n    public class Line { public string Product { get; set; } }\n    public class Customer { public string Name { get; set; } }\n" +
            "    public class Order { public Customer Customer { get; set; } public List<Line> Lines { get; } = new List<Line>(); public decimal Total; }\n}\n";

        static async Task<string> In(string code, string members = "", string? more = null)
        {
            using var repo = new TempRepo();
            repo.Write("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Types.cs", Types);
            if (more is not null) repo.Write("Services.cs", more);
            var content = "using System.Collections.Generic;\n\nnamespace Shop\n{\n    public class Export\n    {\n        " + members + "\n        public void Write(List<Order> orders, Line first)\n        {\n            " + code + "\n        }\n    }\n}\n";
            var result = await new WriteTool(Check).ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = "Export.cs", ["content"] = content }), repo.Context(), CancellationToken.None);
            Assert.False(result.IsError, result.Output);
            return result.Output;
        }

        [Theory]
        [InlineData("foreach (var order in orders) foreach (var line in order.Lines) { var c = line.Customer; }", "order has Customer: write order.Customer, not line.Customer. Line (Types.cs) has: string Product.")]
        [InlineData("foreach (var order in orders) foreach (var line in order.Lines) { var c = line.Order?.Customer?.Name; }", "order is an Order: write order, not line.Order. Line (Types.cs) has: string Product.")]
        [InlineData("foreach (var order in orders) foreach (var line in order.Lines) { var c = line.Total; }", "order has Total: write order.Total, not line.Total.")] // a field
        [InlineData("foreach (var order in orders) foreach (var line in order.Lines) { var c = line.Prodct; }", "Did you mean Product?")]
        public async Task The_object_that_has_it_is_named(string code, string told) => Assert.Contains(told, await In(code));

        [Fact]
        public async Task A_field_of_the_class_counts_when_no_variable_has_it()
        {
            Assert.Contains("_order has Customer: write _order.Customer, not first.Customer.", await In("var c = first.Customer;", "Order _order = new Order();"));
            Assert.Contains("order has Customer: write order.Customer, not first.Customer.", await In("var order = orders[0]; var c = first.Customer;", "Order _order = new Order();"));
        }

        [Theory]
        [InlineData("Order a = orders[0], b = orders[1]; var c = first.Customer;")] // either could be meant
        [InlineData("var c = first.Customer; var later = orders[0];")] // not there yet
        [InlineData("var order = orders[0]; var c = first.Discount;")]
        public async Task Nothing_is_guessed(string code)
        {
            var output = await In(code);
            Assert.Contains("CS1061", output);
            Assert.DoesNotContain(": write ", output);
        }

        const string Services = "namespace Shop\n{\n    public class Inventory { public int StockOf(string product) => 1; }\n    public class Service\n    {\n        readonly Inventory _inventory;\n" +
            "        public Service(Inventory inventory) { _inventory = inventory; }\n        public void Pay(Order order) { }\n    }\n    public class Loose { Inventory _inventory = new Inventory(); public int N => _inventory.StockOf(\"\"); }\n}\n";

        const string Helpers = "static Service NewService(Inventory inventory) => new Service(inventory);\n        static Inventory Stocked(string product) => new Inventory();\n        static void Same(decimal a, decimal b) { }";

        [Theory]
        [InlineData("var order = orders[0]; Same(8m, NewService(new Inventory()).Total(order));", "order has Total itself: write order.Total, not NewService(new Inventory()).Total(order). Service (Services.cs) has: void Pay(Order order).")]
        [InlineData("Order a = orders[0], b = orders[1]; var service = NewService(new Inventory()); Same(8m, service.Total(b));", "b has Total itself: write b.Total, not service.Total(b).")] // which of the two is clear
        public async Task What_the_call_is_given_has_it(string code, string told) => Assert.Contains(told, await In(code, Helpers, Services));

        [Theory]
        [InlineData("var service = NewService(Stocked(\"Pen\"));\n            var n = service.Inventory.StockOf(\"Pen\");", "Service keeps its Inventory to itself (_inventory is private); it is the one that Service was given. " +
            "Before line 12 add: var inventory = Stocked(\"Pen\"); then in line 12 write inventory for Stocked(\"Pen\"), and here inventory, not service.Inventory.")]
        [InlineData("var mine = Stocked(\"Pen\"); var service = new Service(mine); var n = service.Inventory.StockOf(\"Pen\");", "Here that is mine: write mine, not service.Inventory.")]
        [InlineData("var other = Stocked(\"Ink\"); var mine = Stocked(\"Pen\"); var service = NewService(mine); var n = service.Inventory.StockOf(\"Pen\");", "Here that is mine: write mine, not service.Inventory.")] // not the other one
        [InlineData("var mine = Stocked(\"Pen\"); Service service; service = NewService(mine); var n = service.Inventory.StockOf(\"Pen\");", "mine is an Inventory: write mine, not service.Inventory.")]
        [InlineData("int inventory = 1; var service = new Service(new Inventory()); var n = service.Inventory.StockOf(\"Pen\");", "add: var givenInventory = new Inventory(); then")] // the name is taken
        [InlineData("var n = NewService(new Inventory()).Inventory.StockOf(\"Pen\");", "Keep that Inventory in a variable before you give it, and use the variable, not NewService(new Inventory()).Inventory.")]
        public async Task What_an_object_was_given_is_used_directly(string code, string told)
        {
            var output = await In(code, Helpers, Services);
            Assert.True(output.Contains(told), output);
        }

        [Fact]
        public async Task An_object_that_makes_it_itself_was_not_given_it() => Assert.DoesNotContain("keeps its", await In("var n = new Loose().Inventory.StockOf(\"Pen\");", Helpers, Services));
    }
}
