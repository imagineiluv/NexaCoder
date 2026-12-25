using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A name that the file of a call does not declare: it is in the other part of the class, in another class, or it is new.</summary>
    public class DeclaredElsewhereTests
    {
        const string Form = "namespace Desk\n{\n    public partial class MainForm : Form\n    {\n        readonly OrderFeed _feed;\n\n        void ShowOrders() => orderGrid.Refresh();\n    }\n}\n";

        const string Designer = "namespace Desk\n{\n    partial class MainForm\n    {\n        void InitializeComponent() { }\n\n        private DataGridView orderGrid;\n    }\n}\n";

        const string Feed = "namespace Desk\n{\n    public class OrderFeed\n    {\n        public OrderFeed() { }\n        public void Load() { }\n        public int Count => 0;\n    }\n}\n";

        static ToolContext Open(TempRepo repo)
        {
            repo.Write("Desk/MainForm.cs", Form);
            repo.Write("Desk/MainForm.Designer.cs", Designer);
            repo.Write("Desk/OrderFeed.cs", Feed);
            return repo.Context();
        }

        static async Task<string> Read(ToolContext context, string symbol, string path = "Desk/MainForm.cs") =>
            (await new ReadTool(new SymbolIndex()).Run(context, new { path, symbol })).Output;

        static async Task<ToolResult> Replace(ToolContext context, string symbol, string code, string path = "Desk/MainForm.cs")
        {
            await new ReadTool().Run(context, new { path });
            return await new ReplaceSymbolTool(index: new SymbolIndex()).Run(context, new { path, symbol, new_code = code });
        }

        [Theory]
        [InlineData("MainForm.orderGrid")]
        [InlineData("orderGrid")]
        public async Task A_member_in_the_other_part_of_the_class_is_read_there(string symbol)
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            var output = await Read(context, symbol);
            Assert.StartsWith($"[{symbol} is not in Desk/MainForm.cs, but in Desk/MainForm.Designer.cs]\nDesk/MainForm.Designer.cs (lines 7-7 of 9)", output);
            Assert.Contains("private DataGridView orderGrid;", output);
            Assert.Equal(1, context.Stats[AgentStats.ReadElsewhere]);
            Assert.True(context.Tracker.HasRead(context.ResolvePath("Desk/MainForm.Designer.cs")));
        }

        [Fact]
        public async Task The_part_of_the_own_class_comes_before_another_class()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            repo.Write("Desk/OtherForm.cs", "namespace Desk { class OtherForm { int orderGrid; } }\n");
            Assert.Contains("but in Desk/MainForm.Designer.cs]", await Read(context, "orderGrid"));
        }

        [Fact]
        public async Task In_several_files_the_places_are_named()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            repo.Write("Desk/StockFeed.cs", "namespace Desk { class StockFeed { void Load() { } } }\n");
            Assert.StartsWith("ERROR: No declaration named 'Load' in Desk/MainForm.cs. It is declared in Desk/OrderFeed.cs:6, Desk/StockFeed.cs:1. Declared: ", await Read(context, "Load"));
        }

        [Fact]
        public async Task A_member_that_the_type_does_not_have_is_answered_with_what_it_has()
        {
            using var repo = new TempRepo();
            var output = await Read(Open(repo), "OrderFeed.LoadAsync");
            Assert.StartsWith("ERROR: No declaration named 'OrderFeed.LoadAsync' in Desk/MainForm.cs. OrderFeed is in Desk/OrderFeed.cs, and has no LoadAsync. It has: OrderFeed, Load, Count. Declared: ", output);
        }

        [Fact]
        public async Task A_name_that_is_nowhere_is_said_as_before()
        {
            using var repo = new TempRepo();
            Assert.StartsWith("ERROR: No declaration named 'Missing' in Desk/MainForm.cs. Declared: Desk.MainForm", await Read(Open(repo), "Missing"));
        }

        [Fact]
        public async Task A_member_in_the_other_part_is_not_added_here()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            var result = await Replace(context, "MainForm.InitializeComponent", "void InitializeComponent() { orderGrid = null; }");
            Assert.True(result.IsError);
            Assert.Contains("It is declared in Desk/MainForm.Designer.cs:5. Read it there, and call replace_symbol with that path.", result.Output);
            Assert.Equal(Form, repo.Read("Desk/MainForm.cs"));
        }

        [Theory]
        [InlineData("MainForm.Clear", "void Clear()\n{\n    orderGrid = null;\n}")]
        [InlineData("Clear", "        void Clear()\n        {\n            orderGrid = null;\n        }")]
        [InlineData("Desk.MainForm.Clear()", "partial class MainForm\n{\n    void Clear()\n    {\n        orderGrid = null;\n    }\n}")]
        public async Task A_new_member_is_added_at_the_end_of_the_type(string symbol, string code)
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            var result = await Replace(context, symbol, code);
            Assert.False(result.IsError, result.Output);
            Assert.Contains("added Desk.MainForm.Clear", result.Output);
            Assert.EndsWith("[note] MainForm had no Clear: it was added at the end of MainForm.", result.Output);
            Assert.Equal(Form.Replace("Refresh();\n", "Refresh();\n\n        void Clear()\n        {\n            orderGrid = null;\n        }\n"), repo.Read("Desk/MainForm.cs"));
            Assert.Equal(1, context.Stats[AgentStats.EditMemberAdded]);
        }

        [Theory]
        [InlineData("MainForm.Clear", "void Empty() { }")] // another name
        [InlineData("MainForm.Clear", "void Clear() { }\nvoid Empty() { }")] // which of them?
        [InlineData("MainForm.Show", "void Show() { }")] // or ShowOrders?
        [InlineData("Other.Clear", "void Clear() { }")]
        [InlineData("MainForm.Clear", "void Clear() { ")]
        [InlineData("MainForm.Clear", "")]
        public async Task What_is_not_clearly_a_new_member_is_refused(string symbol, string code)
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            var result = await Replace(context, symbol, code);
            Assert.True(result.IsError);
            Assert.Equal(Form, repo.Read("Desk/MainForm.cs"));
        }

        [Fact]
        public async Task The_first_member_of_an_empty_type()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            repo.Write("Desk/Empty.cs", "class Empty\n{\n}\n");
            Assert.False((await Replace(context, "Empty.Count", "public int Count => 0;", "Desk/Empty.cs")).IsError);
            Assert.Equal("class Empty\n{\n    public int Count => 0;\n}\n", repo.Read("Desk/Empty.cs"));
        }
    }
}
