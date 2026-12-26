using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An edit of a designer file whose old_string was written down from memory: what it changes is written, the rest is not.</summary>
    public class DesignerLinesTests
    {
        const string I = "            ";

        const string Made = I + "this.orderGrid = new System.Windows.Forms.DataGridView();\n" + I + "this.totalLabel = new System.Windows.Forms.Label();\n" + I + "this.closeButton = new System.Windows.Forms.Button();\n";

        const string Grid = I + "// \n" + I + "// orderGrid\n" + I + "// \n" + I + "this.orderGrid.Columns.AddRange(new System.Windows.Forms.DataGridViewColumn[] {\n" + I + "this.idColumn,\n" + I + "this.amountColumn});\n" +
                            I + "this.orderGrid.Name = \"orderGrid\";\n" + I + "this.orderGrid.TabIndex = 0;\n";

        const string Label = I + "// \n" + I + "// totalLabel\n" + I + "// \n" + I + "this.totalLabel.Location = new System.Drawing.Point(12, 322);\n" + I + "this.totalLabel.Name = \"totalLabel\";\n";

        const string Button = I + "// \n" + I + "// closeButton\n" + I + "// \n" + I + "this.closeButton.Name = \"closeButton\";\n" + I + "this.closeButton.Text = \"닫기\";\n" + I + "this.closeButton.Click += new System.EventHandler(this.closeButton_Click);\n";

        const string Window = I + "// \n" + I + "// MainForm\n" + I + "// \n" + I + "this.ClientSize = new System.Drawing.Size(584, 378);\n" + I + "this.Controls.Add(this.totalLabel);\n" + I + "this.Controls.Add(this.orderGrid);\n" + I + "this.Text = \"주문\";\n";

        const string Head = "namespace Desk\n{\n    partial class MainForm\n    {\n        private void InitializeComponent()\n        {\n";

        const string Tail = "        }\n\n        private System.Windows.Forms.DataGridView orderGrid;\n        private System.Windows.Forms.Label totalLabel;\n        private System.Windows.Forms.Button closeButton;\n    }\n}\n";

        const string Code = Head + Made + Grid + Label + Button + Window + Tail;

        static string? Apply(string oldText, string newText) => DesignerLines.Apply(Code, oldText, newText)?.Text;

        /// <summary>The place and the text of the label are invented; what the edit adds is one line for each of two controls.</summary>
        [Fact]
        public void Properties_are_added_below_the_others_of_their_control()
        {
            const string Old = "// totalLabel\nthis.totalLabel.Location = new System.Drawing.Point(12, 315);\nthis.totalLabel.Text = \"합계 0원\";\n";
            const string More = "this.closeButton.Name = \"closeButton\";\nthis.closeButton.Size = new System.Drawing.Size(75, 23);";
            var result = DesignerLines.Apply(Code, Old + More, Old + "this.totalLabel.Anchor = System.Windows.Forms.AnchorStyles.Bottom |\n    System.Windows.Forms.AnchorStyles.Left;\n" + More + "\nthis.closeButton.TabIndex = 4;")!.Value;
            Assert.Equal(Head + Made + Grid + Label + I + "this.totalLabel.Anchor = System.Windows.Forms.AnchorStyles.Bottom | System.Windows.Forms.AnchorStyles.Left;\n" + Button + I + "this.closeButton.TabIndex = 4;\n" + Window + Tail, result.Text);
            Assert.Equal(new[] { (23, "this.totalLabel.Anchor = System.Windows.Forms.AnchorStyles.Bottom | System.Windows.Forms.AnchorStyles.Left;"), (30, "this.closeButton.TabIndex = 4;") }, result.Written);
            Assert.Equal("this.totalLabel.Location = new System.Drawing.Point(12, 315);", result.Unknown);
        }

        [Fact]
        public void A_property_that_is_set_gets_the_new_value() =>
            Assert.Equal(Code.Replace("Point(12, 322)", "Point(12, 340)"),
                Apply("this.totalLabel.AutoSize = true;\nthis.totalLabel.Location = new System.Drawing.Point(12, 315);", "this.totalLabel.AutoSize = true;\nthis.totalLabel.Location = new System.Drawing.Point(12, 340);"));

        [Theory]
        [InlineData("this.orderGrid.CellFormatting += new System.Windows.Forms.DataGridViewCellFormattingEventHandler(this.orderGrid_CellFormatting);")]
        [InlineData("this.orderGrid.DefaultCellStyle.Format = \"N0\";")]
        [InlineData("this.orderGrid.Columns[1].Width = 80;")]
        public void So_do_events_and_properties_of_properties(string line) =>
            Assert.Equal(Head + Made + Grid + I + line + "\n" + Label + Button + Window + Tail, Apply("this.orderGrid.ReadOnly = true;", "this.orderGrid.ReadOnly = true;\n" + line));

        [Fact]
        public void A_control_is_put_on_the_window_after_the_others() =>
            Assert.Equal(Code.Replace("(this.orderGrid);\n", "(this.orderGrid);\n" + I + "this.Controls.Add(this.closeButton);\n"),
                Apply("this.Controls.Add(this.okButton);\n//\n// MainForm\n//", "this.Controls.Add(this.okButton);\nthis.Controls.Add(this.closeButton);\n//\n// MainForm\n//"));

        [Fact]
        public void A_property_of_the_window_goes_to_those_of_the_window() =>
            Assert.Equal(Code.Replace("this.Text = \"주문\";\n", "this.Text = \"주문\";\n" + I + "this.MinimumSize = new System.Drawing.Size(400, 300);\n"),
                Apply("this.Name = \"Main\";", "this.Name = \"Main\";\nthis.MinimumSize = new System.Drawing.Size(400, 300);"));

        [Fact]
        public void Line_breaks_that_were_escaped_twice_are_read_as_such() =>
            Assert.Equal(Head + Made + Grid + I + "this.orderGrid.ReadOnly = true;\n" + Label + Button + Window + Tail,
                Apply("this.orderGrid.MultiSelect = false;\\n            this.orderGrid.Name = \"grid\";", "this.orderGrid.MultiSelect = false;\\n            this.orderGrid.Name = \"grid\";\\n            this.orderGrid.ReadOnly = true;"));

        [Theory]
        [InlineData("this.totalLabel.AutoSize = true;", "")] // it takes something out
        [InlineData("this.totalLabel.AutoSize = true;", "this.closeButton.AutoSize = true;")] // it takes out one thing and adds another
        [InlineData("this.totalLabel.AutoSize = true;", "this.totalLabel.AutoSize = true;\nthis.okButton.Text = \"확인\";")] // the file does not have this control
        [InlineData("this.totalLabel.AutoSize = true;", "this.totalLabel.AutoSize = true;\nthis.closeButton = new System.Windows.Forms.Button();")]
        [InlineData("this.totalLabel.AutoSize = true;", "this.totalLabel.AutoSize = true;\nthis.Controls.Add(this.okButton);")] // nothing makes it
        [InlineData("this.totalLabel.AutoSize = true;", "this.totalLabel.AutoSize = true;\nthis.totalLabel.BringToFront();")]
        [InlineData("this.totalLabel.AutoSize = true;", "this.totalLabel.AutoSize = true;\nthis.closeButton.Click += new System.EventHandler(this.Other);")] // has another one
        [InlineData("this.totalLabel.AutoSize = true;", "this.totalLabel.AutoSize = true;\nthis.totalLabel.Name = \"totalLabel\";")] // it is there already
        [InlineData("this.amountColumn});\nthis.orderGrid.ReadOnly = true;", "this.amountColumn});\nthis.orderGrid.ReadOnly = true;\nthis.orderGrid.TabStop = false;")] // begins within a statement
        [InlineData("// totalLabel", "// totalLabel\nthis.totalLabel.AutoSize = true;")] // nothing to compare with
        [InlineData("this.totalLabel.AutoSize = true;", "this.totalLabel.AutoSize = true;\nif (true) this.totalLabel.Visible = false;")]
        public void Other_edits_are_left_alone(string oldText, string newText) => Assert.Null(Apply(oldText, newText));

        [Fact]
        public void So_are_other_files() =>
            Assert.Null(DesignerLines.Apply("class A\n{\n    void M()\n    {\n        this.a.B = 1;\n    }\n}\n", "this.a.C = 1;", "this.a.C = 1;\nthis.a.D = 2;"));

        [Theory]
        [InlineData("qwen3-8b", true, true)]
        [InlineData("qwen3-8b", false, false)] // switched off with the other things that NexaCoder writes itself
        [InlineData("some-large-model", true, false)]
        public async Task The_edit_is_made_and_the_model_hears_what_was_written(string model, bool auto, bool written)
        {
            using var repo = new TempRepo();
            repo.Write("MainForm.Designer.cs", Code);
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Agent.AutoUsing = auto;
            var context = repo.Context(config: config);
            await new ReadTool().Run(context, new { path = "MainForm.Designer.cs" });
            const string Old = "this.orderGrid.MultiSelect = false;\nthis.orderGrid.ReadOnly = true;\nthis.orderGrid.RowHeadersVisible = false;";
            var result = await new EditTool().Run(context, new { path = "MainForm.Designer.cs", old_string = Old, new_string = Old + "\nthis.orderGrid.AllowUserToAddRows = false;" });
            Assert.Equal(written, !result.IsError);
            Assert.Equal(written, repo.Read("MainForm.Designer.cs").Contains(I + "this.orderGrid.TabIndex = 0;\n" + I + "this.orderGrid.AllowUserToAddRows = false;\n"));
            Assert.Equal(written ? 1 : 0, context.Stats[AgentStats.EditDesignerLines]);
            Assert.Equal(written ? 0 : 1, context.Stats[AgentStats.EditNotFound]);
            if (written)
            {
                Assert.Contains("(+1 -0 lines", result.Output);
                Assert.Contains("[note] old_string is not in MainForm.Designer.cs: the file does not have this.orderGrid.MultiSelect = false;. Only what the edit changes was written: line 18: this.orderGrid.AllowUserToAddRows = false; Everything else is as it was.", result.Output);
            }
        }
    }
}
