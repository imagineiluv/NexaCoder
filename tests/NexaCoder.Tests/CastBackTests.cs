using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"_inventory = inventory as Inventory", after the class was given an interface.</summary>
    public class CastBackTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Types =
            "using System;\n\nnamespace Shop\n{\n    public interface IInventory { int Count { get; } }\n    public class Inventory : IInventory { public int Count => 0; public void Audit() { } }\n" +
            "    public class Report { public Report(Inventory inventory) { } }\n    public class Shape { }\n    public class Circle : Shape { }\n}\n";

        const string Taken = "        public OrderService(Inventory inventory)\n        {\n            _inventory = inventory;\n        }";

        static string File(string constructor) =>
            "using System;\n\nnamespace Shop\n{\n    public class OrderService\n    {\n        readonly Inventory _inventory;\n        object _any;\n        Circle _circle;\n\n" + constructor + "\n    }\n}\n";

        static async Task<(string Output, ToolContext Context, string? Review)> Edit(string now, string old = Taken)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Types.cs", Types);
            repo.Write("Shop/OrderService.cs", File(old));
            repo.Write("before.txt", File(old));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Shop/OrderService.cs" });
            var output = (await new EditTool(Check).Run(context, new { path = "Shop/OrderService.cs", old_string = old, new_string = now })).Output;
            var review = await Check.CastsBackAsync(context, new[] { new ChangedFile(repo.Path_("Shop/OrderService.cs"), repo.Path_("before.txt"), new[] { 1 }) }, CancellationToken.None);
            return (output, context, review);
        }

        static string With(string type, string body) => "        public OrderService(" + type + ")\n        {\n            " + body + "\n        }";

        const string Advice = "Make the field _inventory in line 7 an IInventory too, and give it the value without a cast.";

        [Fact]
        public async Task The_error_says_what_to_change_instead_of_a_cast()
        {
            var (output, _, _) = await Edit(With("IInventory inventory", "_inventory = inventory;"));
            Assert.Contains("CS0266", output);
            Assert.Contains("Do not cast it: that is only right for Inventory, and not for any other IInventory. " + Advice, output);
        }

        [Theory]
        [InlineData("_inventory = inventory as Inventory;", "line 13: inventory as Inventory is null for every IInventory that is no Inventory, such as a fake in a test. " + Advice)]
        [InlineData("_inventory = (Inventory)inventory;", "line 13: (Inventory)inventory throws for every IInventory that is no Inventory, such as a fake in a test. " + Advice)]
        [InlineData("_inventory = inventory as Inventory ?? throw new ArgumentNullException();", Advice)]
        [InlineData("_any = new Report((Inventory)inventory);", "Make the parameter inventory in line 7 of Types.cs an IInventory too")]
        public async Task A_cast_is_named_after_the_edit_and_in_the_review(string body, string expected)
        {
            var (output, context, review) = await Edit(With("IInventory inventory", body));
            Assert.Contains("WARNING: line 13: ", output);
            Assert.Contains(expected, output);
            Assert.StartsWith("Shop/OrderService.cs, line 13: ", review);
            Assert.Equal(1, context.Stats[AgentStats.EditCastBack]);
        }

        [Theory]
        [InlineData("IInventory inventory", "if (inventory is Inventory real) real.Audit();")]
        [InlineData("IInventory inventory", "var real = inventory as Inventory; if (real != null) real.Audit();")] // asks for more, when it is there
        [InlineData("object sender", "_inventory = (Inventory)sender;")]
        [InlineData("Shape shape", "_circle = (Circle)shape;")] // a base class: may be meant
        [InlineData("Inventory inventory", "_any = (IInventory)inventory;")]
        public async Task Other_casts_are_not(string type, string body)
        {
            var (output, _, review) = await Edit(With(type, body));
            Assert.DoesNotContain("WARNING", output);
            Assert.Null(review);
        }

        [Fact]
        public async Task Nor_one_that_was_there_before() =>
            Assert.Null((await Edit(With("IInventory inventory", "_inventory = (Inventory)inventory; _any = 1;"), With("IInventory inventory", "_inventory = (Inventory)inventory;"))).Review);
    }
}
