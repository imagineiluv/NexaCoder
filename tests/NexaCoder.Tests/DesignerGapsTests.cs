using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Controls and events that a change of a Windows Forms window leaves half done.</summary>
    public class DesignerGapsTests
    {
        const string Designer = "App/MainForm.Designer.cs", Code = "App/MainForm.cs";
        const string Field = "        private System.Windows.Forms.Button closeButton;\n";
        const string NewField = Field + "        private System.Windows.Forms.Button deleteButton;\n";
        const string Missing = "WARNING: the build does not tell, but this is still to do in MainForm.Designer.cs:\n";
        const string Make = "  deleteButton is null when the window opens, because nothing makes it. After line 8: this.deleteButton = new System.Windows.Forms.Button();";
        const string Put = "  deleteButton is not on the window. Before line 13: this.Controls.Add(this.deleteButton);";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        /// <summary>Line 8 makes the button, line 13 puts it on the window.</summary>
        static string Form(string fields = Field, string more = "") =>
            "namespace App\n{\n    partial class MainForm\n    {\n        private void InitializeComponent()\n        {\n            this.grid = new System.Windows.Forms.DataGridView();\n" +
            "            this.closeButton = new System.Windows.Forms.Button();\n            this.SuspendLayout();\n            this.closeButton.Name = \"closeButton\";\n" +
            "            this.closeButton.Click += new System.EventHandler(this.closeButton_Click);\n            this.Load += new System.EventHandler(this.MainForm_Load);\n" +
            "            this.Controls.Add(this.closeButton);\n            this.Controls.Add(this.grid);\n" + more + "            this.ResumeLayout(false);\n        }\n\n" +
            "        private System.Windows.Forms.DataGridView grid;\n" + fields + "    }\n}\n";

        static string Window(string more = "") =>
            "using System;\nusing System.Windows.Forms;\n\nnamespace App\n{\n    public partial class MainForm : Form\n    {\n        public MainForm() => InitializeComponent();\n\n" +
            "        void closeButton_Click(object sender, EventArgs e) => Close();\n\n        void MainForm_Load(object sender, EventArgs e) => Text = \"\";\n" + more + "    }\n}\n";

        static TempRepo Repo(string? designer = null, string? code = null)
        {
            var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
            repo.Write(Designer, designer ?? Form());
            repo.Write(Code, code ?? Window());
            return repo;
        }

        static ToolContext Open(TempRepo repo)
        {
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            return context;
        }

        static async Task<string> Edit(ToolContext context, string path, string old, string code)
        {
            await new ReadTool().Run(context, new { path });
            var result = await new EditTool(Check).Run(context, new { path, old_string = old, new_string = code });
            Assert.False(result.IsError, result.Output);
            return result.Output;
        }

        [Fact]
        public async Task A_new_button_is_followed_until_it_works()
        {
            using var repo = Repo();
            var context = Open(repo);
            Assert.EndsWith("\n" + Missing + Make + "\n" + Put, await Edit(context, Designer, Field, NewField));

            // The other file of the window: the method that nothing calls.
            var method = await Edit(context, Code, "=> Close();\n", "=> Close();\n\n        void deleteButton_Click(object sender, EventArgs e) => Text = \"deleted\";\n");
            Assert.EndsWith("\n" + Missing + Make + "\n" + Put + "\n  Nothing calls deleteButton_Click. In InitializeComponent: this.deleteButton.Click += new System.EventHandler(this.deleteButton_Click);", method);

            repo.Write("build.cmd", "@echo done\r\n@exit /b 0\r\n");
            context.Config.Build.BuildCommand = ".\\build.cmd";
            Assert.Contains("\n" + Missing + Make + "\n" + Put, (await new BuildTool(Check).Run(context, new { })).Output);

            const string made = "            this.closeButton = new System.Windows.Forms.Button();\n", name = "            this.closeButton.Name = \"closeButton\";\n", add = "            this.Controls.Add(this.closeButton);\n";
            Assert.EndsWith("\n" + Missing + Put.Replace("13", "14") + "\n  Nothing calls deleteButton_Click. In InitializeComponent: this.deleteButton.Click += new System.EventHandler(this.deleteButton_Click);",
                await Edit(context, Designer, made, made + made.Replace("close", "delete")));
            Assert.EndsWith("\n" + Missing + "  Nothing calls deleteButton_Click. In InitializeComponent: this.deleteButton.Click += new System.EventHandler(this.deleteButton_Click);",
                await Edit(context, Designer, add, add + add.Replace("close", "delete")));
            Assert.EndsWith("\n" + Missing + "  Nothing calls deleteButton_Click. After line 12: this.deleteButton.Click += new System.EventHandler(this.deleteButton_Click);",
                await Edit(context, Designer, name, name + name.Replace("close", "delete")));
            Assert.DoesNotContain("still to do", await Edit(context, Designer, name, name + "            this.deleteButton.Click += new System.EventHandler(this.deleteButton_Click);\n"));
            Assert.DoesNotContain("still to do", (await new BuildTool(Check).Run(context, new { })).Output);
            Assert.Equal(5, context.Stats[AgentStats.EditDesigner]);
            Assert.Equal(1, context.Stats[AgentStats.BuildDesigner]);
        }

        const string Named = "            this.closeButton.Name = \"closeButton\";\n";
        const string NewButton = Named + "            this.deleteButton.Name = \"deleteButton\";\n            this.deleteButton.Text = \"Delete\";\n";
        const string Written = "\nNexaCoder also wrote what deleteButton still needed in InitializeComponent: line 9: this.deleteButton = new System.Windows.Forms.Button(); line 16: this.Controls.Add(this.deleteButton); Do not write it again.\n";

        /// <summary>Told twelve times which line is missing, a model turned two others about.</summary>
        [Fact]
        public async Task A_button_that_nothing_makes_is_made()
        {
            using var repo = Repo();
            var context = Open(repo);
            await Edit(context, Designer, Field, NewField);
            Assert.Equal(0, context.Stats[AgentStats.EditControlsMade]); // the model may be about to write it

            var output = await Edit(context, Designer, Named, NewButton);
            Assert.Contains(Written, output);
            Assert.Contains("\nLines 11-14 now:\n   11|             this.closeButton.Name = \"closeButton\";\n   12|             this.deleteButton.Name = \"deleteButton\";\n", output);
            Assert.DoesNotContain("still to do", output);
            Assert.Equal(Form(NewField).Replace(Named, NewButton)
                .Replace("            this.closeButton = new System.Windows.Forms.Button();\n", "            this.closeButton = new System.Windows.Forms.Button();\n            this.deleteButton = new System.Windows.Forms.Button();\n")
                .Replace("            this.Controls.Add(this.closeButton);\n", "            this.Controls.Add(this.deleteButton);\n            this.Controls.Add(this.closeButton);\n"), repo.Read(Designer));
            Assert.Equal(1, context.Stats[AgentStats.EditControlsMade]);
        }

        /// <summary>The model goes on with its own list, whatever it was told.</summary>
        [Fact]
        public async Task A_line_that_is_there_already_is_left_out()
        {
            using var repo = Repo();
            var context = Open(repo);
            await Edit(context, Designer, Field, NewField);
            await Edit(context, Designer, Named, NewButton);
            var before = repo.Read(Designer);

            const string layout = "            this.SuspendLayout();\n", grid = "            this.Controls.Add(this.grid);\n";
            var again = await new EditTool(Check).Run(context, new { path = Designer, old_string = layout, new_string = layout + "            this.deleteButton = new System.Windows.Forms.Button();\n" });
            Assert.StartsWith("ERROR: The change would leave the file unchanged: App/MainForm.Designer.cs has exactly this code already", again.Output);
            Assert.Equal(before, repo.Read(Designer));

            var more = await Edit(context, Designer, grid, grid + "            this.Controls.Add(this.deleteButton);\n            this.Text = \"Orders\";\n");
            Assert.Contains("\nNexaCoder left out what the file has already: this.Controls.Add(this.deleteButton);\n", more);
            Assert.Equal(before.Replace(grid, grid + "            this.Text = \"Orders\";\n"), repo.Read(Designer));
            Assert.Equal(1, context.Stats[AgentStats.EditControlsTwice]);
        }

        [Fact]
        public async Task Both_edits_in_the_other_order()
        {
            using var repo = Repo();
            var context = Open(repo);
            Assert.DoesNotContain("also wrote", await Edit(context, Designer, Named, NewButton)); // no field, so nobody knows what it is
            Assert.Contains(Written, await Edit(context, Designer, Field, NewField));
        }

        [Fact]
        public async Task With_a_panel_it_is_not_guessed_where_it_goes()
        {
            using var repo = Repo(Form(more: "            this.grid.Controls.Add(this.closeButton);\n"));
            var context = Open(repo);
            await Edit(context, Designer, Field, NewField);
            var output = await Edit(context, Designer, Named, NewButton);
            Assert.Contains(" line 9: this.deleteButton = new System.Windows.Forms.Button(); Do not write it again.", output);
            Assert.Contains("deleteButton is not on the window.", output);
        }

        [Fact]
        public async Task What_was_open_before_the_request_and_what_is_made_elsewhere_stays()
        {
            using var repo = Repo(Form(NewField), Window("        void Make() => deleteButton = new Button();\n"));
            var context = Open(repo);
            Assert.DoesNotContain("also wrote", await Edit(context, Designer, Named, NewButton));

            using var other = Repo(Form(NewField));
            Assert.DoesNotContain("also wrote", await Edit(Open(other), Designer, Named, NewButton));

            using var off = Repo();
            context = Open(off);
            context.Config.Agent.AutoUsing = false;
            await Edit(context, Designer, Field, NewField);
            Assert.Contains("\n" + Missing + Make, await Edit(context, Designer, Named, NewButton));
        }

        [Fact]
        public async Task An_event_that_is_disconnected_is_named()
        {
            using var repo = Repo();
            var output = await Edit(Open(repo), Designer, "            this.Load += new System.EventHandler(this.MainForm_Load);\n", "            this.Text = \"\";\n");
            Assert.EndsWith("\n" + Missing + "  Nothing calls MainForm_Load. After line 12: this.Load += new System.EventHandler(this.MainForm_Load);", output);
        }

        [Fact]
        public async Task A_window_with_panels_leaves_the_place_open()
        {
            const string panel = "        private System.Windows.Forms.Panel panel;\n";
            using var repo = Repo(Form(panel + Field, "            this.panel = new System.Windows.Forms.Panel();\n            this.Controls.Add(this.panel);\n            this.panel.Controls.Add(this.grid);\n"));
            Assert.EndsWith("this.Controls.Add(this.deleteButton); Or add it to the panel it belongs to.", await Edit(Open(repo), Designer, Field, NewField));
        }

        [Theory]
        [InlineData("        private System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();\n")] // it is on no window
        [InlineData("        private System.Windows.Forms.Button other = new System.Windows.Forms.Button();\n\n        void Show2() => Controls.AddRange(new System.Windows.Forms.Control[] { other });\n")]
        [InlineData("        private System.Windows.Forms.ContextMenuStrip menu = new System.Windows.Forms.ContextMenuStrip();\n")]
        [InlineData("        private System.Windows.Forms.Control over;\n\n        void Over(System.Windows.Forms.Control c) { over = c; Controls.Add(over); }\n")]
        [InlineData("        private int count;\n")]
        [InlineData("        void Read_File(object sender, System.EventArgs e) { }\n")]
        public async Task What_is_complete_or_no_control_is_not(string code)
        {
            using var repo = Repo();
            Assert.DoesNotContain("still to do", await Edit(Open(repo), Designer, Field, Field + code));
        }

        [Fact]
        public async Task What_was_so_before_the_request_is_not_said()
        {
            using var repo = Repo(Form(NewField), Window("\n        void grid_Click(object sender, EventArgs e) { }\n"));
            var context = Open(repo);
            Assert.DoesNotContain("still to do", await Edit(context, Designer, "\"closeButton\"", "\"close\""));
            Assert.DoesNotContain("still to do", await Edit(context, Code, "Text = \"\"", "Text = \"App\""));
        }

        [Fact]
        public async Task The_review_says_it_again()
        {
            using var repo = Repo();
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = Designer })
                .ThenCall("edit", new { path = Designer, old_string = Field, new_string = NewField })
                .ThenAnswer("Done.").ThenAnswer("OK").ThenAnswer("OK");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool(Check)), context, new SystemPromptBuilder(repo.Root, config, "")) { CheckDesigner = (files, token) => Check.DesignerGapsAsync(context, files, token) };

            await agent.RunAsync("Add a delete button", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("The build does not tell, but this is still to do in MainForm.Designer.cs:\n" + Make + "\n" + Put, llm.Requests[3].Messages.Last().Content);
            Assert.Equal(1, context.Stats[AgentStats.ReviewDesigner]);
        }
    }
}
