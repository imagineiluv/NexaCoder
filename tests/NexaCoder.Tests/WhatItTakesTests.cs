using System.Threading.Tasks;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An argument or a value of the wrong type comes with what belongs there.</summary>
    public class WhatItTakesTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>";

        const string Stock = "namespace Shop\n{\n    public interface IStock { }\n\n    public class Stock : IStock\n    {\n        public void Add(string product, int quantity) { }\n\n        public static void Move(Stock from, Stock to) { }\n    }\n\n" +
                             "    public class Line\n    {\n        public Line(string product, decimal price, int quantity) { }\n    }\n\n    public enum Grade { Normal, Vip }\n\n    public enum Level { Low, High }\n\n    public class Order\n    {\n        public Order(string id, string customer, int quantity, decimal unitPrice) { }\n    }\n}\n";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        static async Task<string> Write(string code)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            repo.Write("Shop/Stock.cs", Stock);
            var content = "using System.Windows.Forms;\n\nnamespace Shop\n{\n    class A\n    {\n        void Run(Stock stock, IStock other, DataGridView grid, Grade grade)\n        {\n            " + code + "\n        }\n    }\n}\n";
            return (await new WriteTool(Check).Run(repo.Context(), new { path = "Shop/A.cs", content })).Output;
        }

        [Theory]
        [InlineData("grid.AutoResizeColumns(DataGridViewAutoSizeColumnMode.AllCells);", "Write DataGridViewAutoSizeColumnsMode.AllCells: AutoResizeColumns takes a DataGridViewAutoSizeColumnsMode, not a DataGridViewAutoSizeColumnMode.")]
        [InlineData("grid.AutoSizeColumnsMode = System.Windows.Forms.DataGridViewAutoSizeColumnMode.Fill;", "Write System.Windows.Forms.DataGridViewAutoSizeColumnsMode.Fill: here belongs a DataGridViewAutoSizeColumnsMode, not a DataGridViewAutoSizeColumnMode.")]
        [InlineData("grade = Level.High;", "Here belongs a Grade, not a Level. It has: Normal, Vip.")]
        [InlineData("stock.Add(\"Pen\");", "There is Add(string product, int quantity) in Stock.cs line 7.")]
        [InlineData("stock.Add(\"Pen\", 1, 2);", "There is Add(string product, int quantity) in Stock.cs line 7.")]
        [InlineData("stock.Add(3, \"Pen\");", "There is Add(string product, int quantity) in Stock.cs line 7.")]
        [InlineData("_ = new Line(\"Pen\", 1, 10m);", "There is new Line(string product, decimal price, int quantity) in Stock.cs line 14.")]
        [InlineData("_ = new Line();", "There is new Line(string product, decimal price, int quantity) in Stock.cs line 14.")]
        [InlineData("Stock.Move(stock, other);", "There is Move(Stock from, Stock to) in Stock.cs line 9. To give it an IStock, make the type of that parameter IStock.")]
        public async Task The_hint_says_what_belongs_there(string code, string hint) => Assert.Contains("\n    " + hint + "\n", await Write(code) + "\n");

        const string Order = "There is new Order(string id, string customer, int quantity, decimal unitPrice) in Stock.cs line 23.";

        /// <summary>The compiler says "unitPrice" for the first two, and a model sent the same line seven times.</summary>
        [Theory]
        [InlineData("string customerName = \"\"; decimal unitPrice = 1; _ = new Order(customerName, (int)count.Value, unitPrice);", " By the names, what is missing is id: new Order(id, customerName, (int)count.Value, unitPrice).", "NumericUpDown count = null; ")]
        [InlineData("string customerName = \"\"; _ = new Order(customerName, (int)quantityBox.Value, _unitPrice);", " By the names, what is missing is id: new Order(id, customerName, (int)quantityBox.Value, _unitPrice).", "NumericUpDown quantityBox = null; decimal _unitPrice = 1; ")]
        [InlineData("_ = new Order(id, 3, 1m);", " By the names, what is missing is customer: new Order(id, customer, 3, 1m).", "string id = \"\"; ")]
        [InlineData("_ = new Order(id, customer, quantity);", "", "string id = \"\", customer = \"\"; int quantity = 1; ")] // the compiler is right
        [InlineData("_ = new Order(\"a\", 3, 1m);", "", "")] // it may be the one or the other
        public async Task The_argument_that_is_missing_is_named(string code, string hint, string before) => Assert.Contains("\n    " + Order + hint + "\n", await Write(before + code) + "\n");

        [Fact]
        public async Task It_may_have_come_with_the_constructor()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            repo.Write("Shop/Stock.cs", Stock);
            var context = repo.Context();
            context.Config.Llm.Model = "qwen3-8b";
            var output = (await new WriteTool(Check).Run(context, new
            {
                path = "Shop/OrderForm.cs",
                content = "namespace Shop\n{\n    class OrderForm\n    {\n        public OrderForm(string id, decimal unitPrice)\n        {\n        }\n\n        Order Ok(string customer) => new Order(customer, 1, unitPrice);\n    }\n}\n",
            })).Output;
            Assert.Contains("also kept unitPrice of the constructor", output);
            Assert.Contains(" By the names, what is missing is id: new Order(id, customer, 1, unitPrice). id came with the constructor of this class: use that.", output);
        }

        [Theory]
        [InlineData("string text = 3;")]
        [InlineData("grid.Refresh(3);")] // not of this repository: the message has to do
        [InlineData("grade = 7m;")]
        public async Task Otherwise_there_is_none(string code)
        {
            var output = await Write(code);
            Assert.Contains("adds compile errors", output);
            Assert.DoesNotContain("There is", output);
            Assert.DoesNotContain("belongs", output);
        }
    }
}
