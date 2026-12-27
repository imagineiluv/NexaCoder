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

        static async Task<string> In(string code, string members = "")
        {
            using var repo = new TempRepo();
            repo.Write("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Types.cs", Types);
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
    }
}
