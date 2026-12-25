using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An interface that a request makes from a class: a member in another form is told while the interface is written, not when the class fails.</summary>
    public class InterfaceGapTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Stock = @"using System.Collections.Generic;

namespace Shop
{
    public sealed class Stock
    {
        readonly Dictionary<string, int> _items = new Dictionary<string, int>();

        public int Count => _items.Count;
        public int Limit { get; private set; }
        public void Add(string product, int quantity) => _items[product] = quantity;
        public IReadOnlyList<string> Names(bool sorted) => new List<string>(_items.Keys);
        static public void Clear(string all) { }
        void Hidden(int x) { }
    }
}
";

        static string Interface(string members, string name = "IStock") => "using System.Collections.Generic;\n\nnamespace Shop\n{\n    public interface " + name + "\n    {\n        " + members + "\n    }\n}\n";

        static ToolContext Open(TempRepo repo)
        {
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Stock.cs", Stock);
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            return context;
        }

        static async Task<string> Write(ToolContext context, string members, string name = "IStock") =>
            (await new WriteTool(Check).Run(context, new { path = "Shop/" + name + ".cs", content = Interface(members, name) })).Output;

        static async Task<string> Implement(ToolContext context)
        {
            await new ReadTool().Run(context, new { path = "Shop/Stock.cs" });
            return (await new EditTool(Check).Run(context, new { path = "Shop/Stock.cs", old_string = "public sealed class Stock", new_string = "public sealed class Stock : IStock" })).Output;
        }

        [Theory]
        [InlineData("void Add(string product);", "  line 7: void Add(string product); has to be void Add(string product, int quantity);")]
        [InlineData("long Count { get; }", "  line 7: long Count { get; } has to be int Count { get; }")]
        [InlineData("int Limit { get; set; }", "  line 7: int Limit { get; set; } has to be int Limit { get; }")]
        [InlineData("List<string> Names(bool sorted);", "  line 7: List<string> Names(bool sorted); has to be IReadOnlyList<string> Names(bool sorted);")]
        public async Task A_member_in_another_form_is_told(string member, string expected)
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            var output = await Write(context, member);
            Assert.Contains("WARNING: Stock has these members in another form than IStock. If Stock is to implement IStock, change them in IStock now:\n" + expected, output);
            Assert.Contains("Leave the members of Stock as they are: other code uses them.", output);
            Assert.Equal(1, context.Stats[AgentStats.EditNewInterface]);
        }

        [Fact]
        public async Task The_same_interface_once_more_is_told_what_is_still_to_do()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            await Write(context, "void Add(string product);");
            var again = await new EditTool(Check).Run(context, new { path = "Shop/IStock.cs", old_string = "void Add(string product);", new_string = "void Add(string product);" });
            Assert.True(again.IsError);
            Assert.Contains("identical. Nothing was changed, and this is still to do: Stock has these members in another form than IStock.", again.Output);
            Assert.Contains("  line 7: void Add(string product); has to be void Add(string product, int quantity);", again.Output);
            Assert.DoesNotContain("Nothing is left to do", again.Output);
        }

        [Theory]
        [InlineData("int Count { get; } int Limit { get; } void Add(string item, int count); IReadOnlyList<string> Names(bool sorted);")]
        [InlineData("void Remove(string product);")] // Stock gets it next
        [InlineData("void Hidden(string x); void Clear(int x);")]
        public async Task One_that_fits_hears_nothing(string members)
        {
            using var repo = new TempRepo();
            Assert.DoesNotContain("another form", await Write(Open(repo), members));
        }

        [Fact]
        public async Task An_interface_of_another_name_is_not_compared()
        {
            using var repo = new TempRepo();
            Assert.DoesNotContain("another form", await Write(Open(repo), "void Add(string product);", "IStore"));
        }

        [Fact]
        public async Task An_interface_that_was_there_before_the_request_is_not_compared()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            repo.Write("Shop/IStock.cs", Interface("void Add(string product);"));
            await new ReadTool().Run(context, new { path = "Shop/IStock.cs" });
            var output = (await new EditTool(Check).Run(context, new { path = "Shop/IStock.cs", old_string = "string product", new_string = "string name" })).Output;
            Assert.DoesNotContain("another form", output);
        }

        [Fact]
        public async Task A_class_that_does_not_fit_a_new_interface_stays_as_it_is()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            await Write(context, "void Add(string product);");
            Assert.Contains("IStock is new, Stock is not, and other code uses it: leave Stock as it is, and correct IStock. " +
                            "There, write void Add(string product, int quantity); instead of void Add(string product);", await Implement(context));
        }

        [Fact]
        public async Task With_an_interface_that_was_there_the_class_is_to_change()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            repo.Write("Shop/IStock.cs", Interface("void Add(string product);\n        int Free(string product);"));
            var output = await Implement(context);
            Assert.Contains("Stock has void Add(string product, int quantity), and IStock asks for void Add(string product).", output);
            Assert.Contains("Add it to Stock: public int Free(string product)", output);
            Assert.DoesNotContain("is new", output);
        }
    }
}
