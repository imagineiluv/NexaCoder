using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>DataBoundItem of a grid whose rows come from Rows.Add: it is always null.</summary>
    public class UnboundRowTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Designer = "namespace App\n{\n    partial class MainForm\n    {\n        private void InitializeComponent()\n        {\n            this.grid = new System.Windows.Forms.DataGridView();\n" +
            "            this.Controls.Add(this.grid);\n        }\n\n        private System.Windows.Forms.DataGridView grid;\n    }\n}\n";
        const string Fill = "grid.Rows.Add(\"A-1\", order.Name);";

        static string Window(string delete, string fill = Fill) =>
            "using System;\nusing System.Windows.Forms;\n\nnamespace App\n{\n    public class Order { public string Name { get; set; } }\n    public partial class MainForm : Form\n    {\n        public MainForm() => InitializeComponent();\n" +
            "        void Fill(Order order) { " + fill + " }\n        void Delete(Order order) { " + delete + " }\n        void Use(object o) { }\n        void Bind(DataGridView g) => g.DataSource = null;\n    }\n}\n";

        static async Task<string?> In(string text, string before = "", string designer = Designer)
        {
            using var repo = new TempRepo();
            repo.Write("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
            repo.Write("MainForm.Designer.cs", designer);
            repo.Write("MainForm.cs", text);
            return await Check.UnboundRowAsync(repo.Root, repo.Context().Walker, repo.Path_("MainForm.cs"), before, CancellationToken.None);
        }

        const string Told = "line 11: DataBoundItem is always null here. grid has no DataSource, its rows are written with grid.Rows.Add in line 10. " +
            "Read the cell of the row that has what you need: Cells[0].Value is \"A-1\", Cells[1].Value is order.Name.";

        [Theory]
        [InlineData("var o = (Order)grid.SelectedRows[0].DataBoundItem; Use(o.Name);")]
        [InlineData("Use(grid.CurrentRow?.DataBoundItem);")]
        [InlineData("if (this.grid.Rows[0].DataBoundItem is Order o) Use(o);")]
        [InlineData("foreach (DataGridViewRow row in grid.SelectedRows) Use(row.DataBoundItem);")] // the only grid there is
        public async Task It_is_named_with_the_cells(string delete) => Assert.Equal(Told, await In(Window(delete)));

        const string Read = "Use(grid.CurrentRow?.DataBoundItem);";

        [Theory]
        [InlineData("grid.DataSource = new[] { order };")]
        [InlineData("grid.Rows.Add(1); this.grid.DataSource = null;")]
        [InlineData("grid.Rows.Add(1); Bind(grid);")]
        [InlineData("grid.Rows.Add(1); var g = grid; g.DataSource = null;")]
        [InlineData("Use(order);")] // nothing fills it here
        public async Task A_grid_that_is_bound_or_may_be_is_not(string fill) => Assert.Null(await In(Window(Read, fill)));

        [Fact]
        public async Task Nor_one_that_others_can_reach_or_a_line_from_before()
        {
            Assert.Null(await In(Window(Read), designer: Designer.Replace("private System.Windows.Forms.DataGridView", "public System.Windows.Forms.DataGridView")));
            Assert.Null(await In(Window(Read), before: Window(Read, "Use(order);")));
            Assert.Null(await In(Window("Use(grid.CurrentRow?.Cells[0].Value);")));
        }
    }
}
