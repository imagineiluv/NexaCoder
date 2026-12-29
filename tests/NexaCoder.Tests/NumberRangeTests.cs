using System.Linq;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Values that a NumericUpDown, ProgressBar or TrackBar does not take.</summary>
    public class NumberRangeTests
    {
        static string Designer(string lines) => "namespace Desk\n{\n    partial class OrderForm\n    {\n        private void InitializeComponent()\n        {\n            this.priceBox = new System.Windows.Forms.NumericUpDown();\n" + lines +
            "        }\n        private System.Windows.Forms.NumericUpDown priceBox;\n    }\n}\n";

        static string Form(string line) => "using System.Windows.Forms;\n\nnamespace Desk\n{\n    public partial class OrderForm : Form\n    {\n        public OrderForm(string id, decimal price)\n        {\n            InitializeComponent();\n            " + line + "\n        }\n    }\n}\n";

        [Theory]
        [InlineData("priceBox.Value = price;", "", "nothing sets priceBox.Maximum, so it is 100, and priceBox.Value = price throws an ArgumentOutOfRangeException when price is more than that. Set priceBox.Maximum before, to the largest value it can get.")]
        [InlineData("this.priceBox.Value = 3000;", "", "nothing sets priceBox.Maximum, so it is 100, and priceBox.Value = 3000 throws an ArgumentOutOfRangeException. Set priceBox.Maximum before, to the largest value it can get.")]
        [InlineData("priceBox.Value = 3000m;", "            this.priceBox.Maximum = new decimal(new int[] {\n            999,\n            0,\n            0,\n            0});\n", "priceBox.Value = 3000m throws an ArgumentOutOfRangeException: priceBox.Maximum is 999.")]
        [InlineData("var bar = new TrackBar(); bar.Value = 50;", "", "nothing sets bar.Maximum, so it is 10, and bar.Value = 50 throws an ArgumentOutOfRangeException. Set bar.Maximum before, to the largest value it can get.")]
        [InlineData("var bar = new ProgressBar { Value = 500, Maximum = 1000 };", "", "bar.Value = 500 throws an ArgumentOutOfRangeException: bar.Maximum is still 100 there. Set Maximum before Value.")]
        [InlineData("priceBox.Value = price;", "            this.priceBox.Maximum = 1000000;\n", null)]
        [InlineData("priceBox.Maximum = decimal.MaxValue; priceBox.Value = 3000;", "", null)]
        [InlineData("priceBox.Value = 50;", "", null)]
        [InlineData("priceBox.Value = Math.Min(price, 100);", "", null)]
        [InlineData("priceBox.Value = other.Value;", "", null)]
        [InlineData("order.Value = price;", "", null)] // no control
        [InlineData("", "            ((System.ComponentModel.ISupportInitialize)(this.priceBox)).BeginInit();\n            this.priceBox.Value = 3000;\n            this.priceBox.Maximum = 5000;\n", null)]
        public void A_value_outside_of_the_range_is_named(string line, string designer, string? problem)
        {
            var found = NumberRange.Find(new[] { ("OrderForm.cs", Form(line)), ("OrderForm.Designer.cs", Designer(designer)) });
            if (problem is null) Assert.Empty(found);
            else Assert.Equal(("OrderForm.cs", 10, problem), found.Select(f => (f.Path, f.Line, f.Problem)).Single());
        }

        [Fact]
        public void Only_what_the_request_wrote_is_named()
        {
            using var repo = new TempRepo();
            repo.Write("Desk/OrderForm.cs", Form("priceBox.Value = price;"));
            repo.Write("Desk/OrderForm.Designer.cs", Designer(""));
            repo.Write("before.cs", Form(""));
            var context = repo.Context();
            string? Describe(string? original) => NumberRange.Describe(new[] { new ChangedFile(repo.Path_("Desk/OrderForm.cs"), original is null ? null : repo.Path_(original), new[] { 1 }) }, context.Display);

            Assert.StartsWith("Desk/OrderForm.cs, line 10: nothing sets priceBox.Maximum", Describe("before.cs"));
            Assert.StartsWith("Desk/OrderForm.cs, line 10: ", Describe(null));
            Assert.Null(Describe("Desk/OrderForm.cs"));
        }
    }
}
