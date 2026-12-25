using System;
using System.Threading.Tasks;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The message of the compiler comes with what to do, for mistakes that a small model otherwise makes again and again.</summary>
    public class ScopeHintTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion>{0}</PropertyGroup></Project>";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        static async Task<string> Write(string code, string settings = "")
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", string.Format(Project, settings));
            repo.Write("Shop/OrderStatus.cs", "namespace Shop\n{\n    public enum OrderStatus { New, Paid }\n}\n");
            return (await new WriteTool(Check).Run(repo.Context(), new { path = "Shop/Work/A.cs", content = code })).Output;
        }

        static string Retry(string end) =>
            "using System;\n\nnamespace Shop\n{\n    class A\n    {\n        int Run(Func<int> action, int attempts)\n        {\n            for (int i = 0; i < attempts; i++)\n            {\n                try\n                {\n" +
            "                    var result = action();\n                    return result;\n                }\n                catch (InvalidOperationException ex) when (i < attempts - 1)\n                {\n                    Console.WriteLine(ex.Message);\n                }\n            }\n\n" +
            "            " + end + "\n        }\n    }\n}\n";

        [Theory]
        [InlineData("throw;", "throw; works only inside of a catch clause. To throw here what was caught, keep it: InvalidOperationException last = null; before line 9, last = ex; in the catch clause of line 16, and throw last; here.")]
        [InlineData("throw ex;", "ex is declared in line 16 and exists only in the catch clause that begins in line 16. To use its value here, declare a variable before that, and set it inside.")]
        [InlineData("return result;", "result is declared in line 13 and exists only in the try block that begins in line 11. To use its value here, declare a variable before that, and set it inside.")]
        [InlineData("return i;", "i is declared in line 9 and exists only in the loop that begins in line 9. To use its value here, declare a variable before that, and set it inside.")]
        [InlineData("return nothing;", null)]
        public async Task A_name_of_another_block_comes_with_where_it_is(string end, string? hint)
        {
            var output = await Write(Retry(end));
            Assert.Contains("adds compile errors", output);
            if (hint is null) Assert.DoesNotContain("exists only", output);
            else Assert.Contains("\n    " + hint, output);
        }

        [Fact]
        public async Task With_nullable_types_the_variable_may_be_null() =>
            Assert.Contains("keep it: InvalidOperationException? last = null; before line 9, last = ex; in the catch clause of line 16, and throw last!; here.", await Write(Retry("throw;"), "<Nullable>enable</Nullable>"));

        [Theory]
        [InlineData("", "Item (A.cs, line 7) has no constructor yet, only new Item(). Add one to Item, in a call of its own: public Item(string name, int count) { Name = name; Count = count; }.")]
        [InlineData("public Item(string name) { Name = name; }", "Item (A.cs) has: new Item(string name).")]
        public async Task A_constructor_that_is_missing_comes_with_the_ones_there_are(string constructor, string hint)
        {
            var output = await Write("namespace Shop\n{\n    class A\n    {\n        Item Run(string name) => new Item(name, 1);\n    }\n    class Item\n    {\n        public string Name { get; }\n        public int Count { get; }\n        " + constructor + "\n    }\n}\n");
            Assert.Contains("CS1729", output);
            Assert.Contains(hint, output);
        }

        [Theory]
        [InlineData("int Run() => throw new StockException();", "There is no type StockException in this project or in what it uses, so there is nothing to look for. If this change needs it, create it now: write Shop/Work/StockException.cs. Otherwise use a type that is there.")]
        [InlineData("OrderStatuss _status;", "so there is nothing to look for. Did you mean OrderStatus? If this change needs it, create it now: ")]
        [InlineData("[Fact] void Test() { }", null)] // of a package, more likely
        public async Task A_type_that_is_nowhere_has_to_be_made(string code, string? hint)
        {
            var output = await Write("namespace Shop\n{\n    class A\n    {\n        " + code + "\n    }\n}\n");
            Assert.Contains("CS0246", output);
            if (hint is null) Assert.DoesNotContain("There is no type", output);
            else Assert.Contains(hint, output);
        }

        [Theory]
        [InlineData("var id = Convert.ToInt32(cell.Value); Remove(id.ToString());", "line 8: Convert.ToInt32(cell.Value) makes a number of a text, and it is only used as a text again. A text that is no number, such as the id \"A-002\", throws a FormatException there when the program runs. If it does not have to be a number, keep the text: var id = Convert.ToString(cell.Value); and id instead of id.ToString().")]
        [InlineData("int id = int.Parse(text);\n            if (id.ToString() != text) Remove(id.ToString());", "line 8: int.Parse(text) makes a number of a text, and it is only used as a text again (line 9).")]
        [InlineData("Remove(int.Parse(text).ToString());", "keep the text: text instead of int.Parse(text).ToString().")]
        [InlineData("var id = int.Parse(text); if (id > 0) Remove(id.ToString());", null)]
        [InlineData("var id = int.Parse(text); Remove(id.ToString(\"000\"));", null)]
        [InlineData("var id = int.Parse(text) + 1; Remove(id.ToString());", null)]
        [InlineData("var id = int.Parse(text);", null)]
        [InlineData("var id = int.Parse(text); Remove(id);", null)] // the error comes first
        public async Task A_number_that_is_only_a_text_is_said(string statements, string? note)
        {
            var output = await Write("using System;\nnamespace Shop\n{\n    class Cell { public object Value { get; set; } }\n    class A\n    {\n        void Run(Cell cell, string text)\n            { " + statements + " }\n\n        void Remove(string id) { }\n    }\n}\n");
            if (note is null) Assert.DoesNotContain("makes a number of a text", output);
            else Assert.Contains(note, output);
        }

        [Theory]
        [InlineData("", "Product has no setter, and Sales has no constructor that sets it. Keep the properties as they are and add one: public Sales(string product, int @event) { Product = product; Event = @event; }. Then call new Sales(...) here with the values instead of the braces.")]
        [InlineData("public Sales() { } ", "Product has no setter, and no constructor of Sales sets it: add a parameter for it to the constructor, and give the value there.")]
        public async Task A_class_with_read_only_properties_needs_a_constructor(string constructor, string hint)
        {
            var output = await Write("namespace Shop\n{\n    class A\n    {\n        Sales Make() => new Sales { Product = \"Pen\", Event = 1 };\n    }\n\n    public class Sales\n    {\n        " + constructor +
                "public string Product { get; }\n        public int Event { get; }\n        public int Sum => Event * 2;\n        public string Note { get; } = \"\";\n    }\n}\n");
            Assert.Contains("CS0200", output);
            Assert.Contains("\n    " + hint, output);
        }
    }
}
