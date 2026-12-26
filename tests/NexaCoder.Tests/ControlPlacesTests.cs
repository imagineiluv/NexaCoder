using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A new button with the Location of the button that it was copied from.</summary>
    public class ControlPlacesTests
    {
        const string Path = "App/MainForm.Designer.cs";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        static string Control(string name, string type, int x, int y, int width, int height, string more = "", string parent = "this") =>
            $"            this.{name} = new System.Windows.Forms.{type}();\n            this.{name}.Location = new System.Drawing.Point({x}, {y});\n" +
            $"            this.{name}.Size = new System.Drawing.Size({width}, {height});\n{more}            {parent}.Controls.Add(this.{name});\n";

        static string Form(string controls) =>
            "namespace App\n{\n    partial class MainForm : System.Windows.Forms.Form\n    {\n        private void InitializeComponent()\n        {\n" + controls +
            "            this.ClientSize = new System.Drawing.Size(584, 378);\n        }\n\n" +
            string.Concat(new[] { "Button refreshButton", "Button closeButton", "Button deleteButton", "Label label", "Panel panel", "FlowLayoutPanel flow", "DataGridView grid" }.Select(f => $"        private System.Windows.Forms.{f};\n")) + "    }\n}\n";

        /// <summary>Lines 7 to 10 and 11 to 14.</summary>
        static readonly string Buttons = Control("refreshButton", "Button", 396, 338, 85, 28) + Control("closeButton", "Button", 487, 338, 85, 28);

        static async Task<string> Edit(string before, string after)
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
            repo.Write(Path, Form(before));
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            await new ReadTool().Run(context, new { path = Path });
            var result = await new EditTool(Check).Run(context, new { path = Path, old_string = before, new_string = after });
            Assert.False(result.IsError, result.Output);
            return result.Output;
        }

        static string Delete(int x, int y = 338, string more = "", string parent = "this") => Control("deleteButton", "Button", x, y, 85, 28, more, parent);

        [Fact]
        public async Task A_button_on_another_one_is_told_the_free_place() =>
            Assert.Contains("WARNING: the build does not tell, but this is still to do in MainForm.Designer.cs:\n" +
                "  deleteButton at (396, 338) with 85 x 28 covers refreshButton at (396, 338) with 85 x 28. Free beside it: this.deleteButton.Location = new System.Drawing.Point(305, 338); (line 16)",
                await Edit(Buttons, Buttons + Delete(396)));

        [Fact]
        public async Task A_part_is_enough()
        {
            Assert.Contains("covers refreshButton at (396, 338) with 85 x 28. Free beside it: this.deleteButton.Location = new System.Drawing.Point(305, 338);", await Edit(Buttons, Buttons + Delete(320, 340)));
            Assert.Contains("covers refreshButton at (396, 338) with 85 x 28 and closeButton at (487, 338) with 85 x 28. Free beside it: ", await Edit(Buttons, Buttons + Delete(440, 320)));
        }

        [Fact]
        public async Task Without_room_it_says_so() =>
            Assert.Contains("closeButton at (10, 20) with 570 x 340. Change its Location in line 12, or make room for it.",
                await Edit(Control("closeButton", "Button", 10, 20, 570, 340), Control("closeButton", "Button", 10, 20, 570, 340) + Delete(20)));

        [Fact]
        public async Task A_label_that_hangs_into_the_box_below_it_goes_up()
        {
            var box = Control("closeButton", "Button", 12, 62, 200, 20);
            Assert.Contains("label at (12, 48) with 100 x 20 covers closeButton at (12, 62) with 200 x 20. Free beside it: this.label.Location = new System.Drawing.Point(12, 42); (line 12)",
                await Edit(box, box + Control("label", "Label", 12, 48, 100, 20)));
            Assert.DoesNotContain("covers", await Edit(box, box + Control("label", "Label", 12, 44, 100, 20))); // two pixels are not seen

            // Both are new, and the box has no other place: below it is the next label.
            var after = Control("closeButton", "Button", 12, 22, 500, 20) + Control("label", "Label", 12, 8, 100, 20) + Control("refreshButton", "Button", 12, 44, 100, 20);
            Assert.Contains("  label at (12, 8) with 100 x 20 covers closeButton at (12, 22) with 500 x 20. Free beside it: this.label.Location = new System.Drawing.Point(12, 2); (line 12)",
                await Edit("            this.SuspendLayout();\n", after));
        }

        [Fact]
        public async Task A_control_that_was_moved_or_made_larger_counts_too() =>
            Assert.Contains("refreshButton at (396, 338) with 150 x 28 covers closeButton at (487, 338) with 85 x 28.", await Edit(Buttons, Buttons.Replace("Point(396, 338);\n            this.refreshButton.Size = new System.Drawing.Size(85, 28)", "Point(396, 338);\n            this.refreshButton.Size = new System.Drawing.Size(150, 28)")));

        [Fact]
        public async Task What_stands_beside_others_is_right() => Assert.DoesNotContain("WARNING", await Edit(Buttons, Buttons + Delete(305) + Control("label", "Label", 12, 338, 60, 13)));

        [Theory]
        [InlineData("            this.deleteButton.Visible = false;\n")] // shown instead of the other one
        [InlineData("            this.deleteButton.Dock = System.Windows.Forms.DockStyle.Bottom;\n")]
        public async Task Nor_what_is_hidden_or_docked(string more) => Assert.DoesNotContain("covers", await Edit(Buttons, Buttons + Delete(396, more: more)));

        [Fact]
        public async Task Nor_what_is_on_another_panel_or_a_picture()
        {
            var panel = Buttons + Control("panel", "Panel", 380, 300, 200, 78);
            Assert.DoesNotContain("covers", await Edit(panel, panel + Delete(396, parent: "this.panel"))); // the numbers are those of the panel
            Assert.DoesNotContain("covers", await Edit(panel, panel + Delete(396, 305)));
            var flow = Control("flow", "FlowLayoutPanel", 0, 0, 200, 78) + Control("closeButton", "Button", 3, 3, 85, 28, parent: "this.flow");
            Assert.DoesNotContain("covers", await Edit(flow, flow + Delete(3, 3, parent: "this.flow"))); // it places them itself
        }

        [Fact]
        public async Task Of_a_label_that_sizes_itself_only_the_corner_is_sure()
        {
            const string auto = "            this.label.AutoSize = true;\n";
            var label = Control("label", "Label", 12, 338, 300, 13, auto);
            Assert.DoesNotContain("covers", await Edit(label, label + Delete(100)));
            Assert.Contains("covers label at (12, 338).", await Edit(label, label + Delete(10)));
        }

        const string None = "            this.closeButton.Anchor = System.Windows.Forms.AnchorStyles.None;\n";

        [Fact]
        public async Task An_anchor_of_none_does_not_grow()
        {
            const string grow = "  this.closeButton.Anchor in line 15 is None: the control keeps its size and stays at no edge of the window. To let it grow with the window: this.closeButton.Anchor = " +
                "System.Windows.Forms.AnchorStyles.Top | System.Windows.Forms.AnchorStyles.Bottom | System.Windows.Forms.AnchorStyles.Left | System.Windows.Forms.AnchorStyles.Right; To keep it at a corner, name only the two edges of that.";
            Assert.EndsWith(grow, await Edit(Buttons, Buttons + None));
            Assert.EndsWith("  this.closeButton.Anchor is set 3 times, in lines 15, 16, 17, and only the last one counts. Keep one of them.\n" + grow.Replace("15", "17"), await Edit(Buttons, Buttons + None + None + None));
            Assert.DoesNotContain("WARNING", await Edit(Buttons, Buttons + None.Replace("None;", "Bottom | System.Windows.Forms.AnchorStyles.Right;")));
            Assert.DoesNotContain("WARNING", await Edit(Buttons + None + None, Buttons + None + None + Control("label", "Label", 12, 12, 60, 13))); // was so before
        }

        const string Fill = "            this.grid.Dock = System.Windows.Forms.DockStyle.Fill;\n";

        static readonly string Grid = Control("grid", "DataGridView", 12, 12, 560, 300);

        [Fact]
        public async Task A_grid_that_fills_the_window_takes_the_place_of_the_others()
        {
            const string Rest = " To let it grow and leave them their room, take that line out and have this.grid.Anchor = System.Windows.Forms.AnchorStyles.Top | System.Windows.Forms.AnchorStyles.Bottom | " +
                "System.Windows.Forms.AnchorStyles.Left | System.Windows.Forms.AnchorStyles.Right;";
            Assert.EndsWith("  Dock = Fill in line 19 lets grid take all of the window: refreshButton, closeButton, label stand on top of it and hide a part." + Rest,
                await Edit(Buttons + Grid, Buttons + Grid + Fill + Control("label", "Label", 12, 322, 60, 13, "            this.label.AutoSize = true;\n")));
            Assert.Contains("lets grid take all of the window: closeButton stands on top of it and hides a part.", await Edit(Control("closeButton", "Button", 487, 338, 85, 28), Control("closeButton", "Button", 487, 338, 85, 28) + Grid + Fill));
        }

        [Fact]
        public async Task Alone_or_with_docked_ones_it_does_not()
        {
            Assert.DoesNotContain("WARNING", await Edit(Grid, Grid + Fill));
            var bottom = Control("panel", "Panel", 0, 338, 584, 40, "            this.panel.Dock = System.Windows.Forms.DockStyle.Bottom;\n") + Control("closeButton", "Button", 487, 6, 85, 28, parent: "this.panel");
            Assert.DoesNotContain("WARNING", await Edit(Grid + bottom, Grid + Fill + bottom)); // the button is on the panel
            Assert.DoesNotContain("Dock = Fill", await Edit(Grid, Grid + Fill + Control("label", "Label", 200, 100, 120, 20))); // "no orders" in the middle of it
            Assert.DoesNotContain("WARNING", await Edit(Buttons + Grid + Fill, Buttons + Grid + Fill + "            this.grid.ReadOnly = true;\n")); // was so before
        }

        [Fact]
        public async Task Nor_what_was_so_before() => Assert.DoesNotContain("covers", await Edit(Buttons + Delete(396), Buttons + Delete(396) + Control("label", "Label", 12, 12, 60, 13)));

        [Fact]
        public async Task Controls_added_together_count_as_well()
        {
            var both = (Buttons + Delete(396)).Replace("            this.Controls.Add(this.refreshButton);\n", "").Replace("this.Controls.Add(this.deleteButton);", "this.Controls.AddRange(new System.Windows.Forms.Control[] { this.refreshButton, this.deleteButton });");
            Assert.Contains("deleteButton at (396, 338) with 85 x 28 covers refreshButton", await Edit(Buttons, both));
        }
    }
}
