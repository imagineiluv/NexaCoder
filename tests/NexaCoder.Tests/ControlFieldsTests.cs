using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A designer file that makes its controls and does not declare them.</summary>
    public class ControlFieldsTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Path = "App/OrderForm.Designer.cs";
        const string Code = "using System.Windows.Forms;\n\nnamespace App\n{\n    public partial class OrderForm : Form\n    {\n        public OrderForm() => InitializeComponent();\n    }\n}\n";

        static string Designer(string fields = "", string made = "this.nameBox = new System.Windows.Forms.TextBox();\n            this.okButton = new System.Windows.Forms.Button();") =>
            "namespace App\n{\n    partial class OrderForm\n    {\n        #region Designer\n\n        private void InitializeComponent()\n        {\n            " + made + "\n        }\n\n        #endregion\n" + fields + "    }\n}\n";

        const string Fields = "\n        private System.Windows.Forms.TextBox nameBox;\n        private System.Windows.Forms.Button okButton;\n";

        static TempRepo Repo(string? code = Code)
        {
            var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
            repo.Write("App/Other.cs", "namespace App\n{\n    class Other { }\n}\n");
            if (code != null) repo.Write("App/OrderForm.cs", code);
            return repo;
        }

        static async Task<(string Output, string Text, ToolContext Context)> Write(TempRepo repo, string content)
        {
            var context = repo.Context();
            var result = await new WriteTool(Check).Run(context, new { path = Path, content });
            Assert.False(result.IsError, result.Output);
            return (result.Output, repo.Read(Path).Replace("\r", ""), context);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // the designer file is written first
        public async Task They_are_declared_at_the_end_of_the_class(bool other)
        {
            using var repo = Repo(other ? Code : null);
            var (output, text, context) = await Write(repo, Designer());
            Assert.Equal(Designer(Fields), text);
            Assert.Contains("NexaCoder also declared the fields that were missing at the end of the class: nameBox, okButton. Do not declare them again.", output);
            Assert.DoesNotContain("CS1061", output);
            Assert.Equal(1, context.Stats[AgentStats.EditControlsDeclared]);
        }

        [Fact]
        public async Task Only_those_that_are_missing()
        {
            using var repo = Repo();
            const string had = "\n        private System.Windows.Forms.Button okButton;\n";
            Assert.Equal(Designer(had + "        private System.Windows.Forms.TextBox nameBox;\n"), (await Write(repo, Designer(had))).Text);
        }

        [Fact]
        public async Task The_list_of_components_too()
        {
            using var repo = Repo();
            Assert.EndsWith("\n        private System.ComponentModel.IContainer components;\n        private System.Windows.Forms.Timer timer;\n    }\n}\n",
                (await Write(repo, Designer(made: "this.components = new System.ComponentModel.Container();\n            this.timer = new System.Windows.Forms.Timer(this.components);"))).Text);
        }

        [Fact]
        public async Task A_file_that_is_written_again_as_well()
        {
            using var repo = Repo();
            repo.Write(Path, Designer(Fields));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = Path });
            var result = await new WriteTool(Check).Run(context, new { path = Path, content = Designer().Replace("Button();", "Button();\n            this.okButton.Text = \"OK\";"), confirm_removal = true });
            Assert.Contains("at the end of the class: nameBox, okButton.", result.Output);
            Assert.Contains(Fields, repo.Read(Path).Replace("\r", ""));
        }

        [Fact]
        public async Task Not_those_of_the_other_file_or_of_the_base_class()
        {
            var designer = Designer();
            using var other = Repo(Code.Replace("InitializeComponent();\n", "InitializeComponent();\n" + Fields));
            Assert.Equal(designer, (await Write(other, designer)).Text);
            using var inherited = Repo(Code.Replace(": Form", ": BaseForm") + "\nnamespace App\n{\n    public class BaseForm : Form\n    {\n        protected TextBox nameBox;\n        protected Button okButton;\n    }\n}\n");
            Assert.Equal(designer, (await Write(inherited, designer)).Text);
            using var unknown = Repo(Code.Replace(": Form", ": VendorForm")); // it may have them
            Assert.Equal(designer, (await Write(unknown, designer)).Text);
        }

        [Fact]
        public async Task Nor_what_is_no_control()
        {
            using var repo = Repo();
            var content = Designer(made: "this.count = new object();\n            var box = new System.Windows.Forms.TextBox();\n            this.Icon = new System.Drawing.Icon(\"a.ico\");");
            var (output, text, _) = await Write(repo, content);
            Assert.Equal(content, text);
            Assert.DoesNotContain("also declared", output);
        }
    }
}
