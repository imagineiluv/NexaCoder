using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A parameter of the constructor that another method uses gets its field.</summary>
    public class KeptParametersTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Constructor = "        public OrderForm(string id, decimal unitPrice)\n        {\n            Text = \"New\";\n        }\n";
        const string Click = "\n        void Ok(string customer)\n        {\n            Result = id + customer + unitPrice;\n        }\n";

        static string Form(string members, string end = "") =>
            "namespace Shop\n{\n    public partial class OrderForm\n    {\n" + members + "\n        public string Text { get; set; }\n        public string Result { get; set; }\n    }\n" + end + "}\n";

        static ToolContext Open(TempRepo repo, string model = "qwen3-8b")
        {
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Other.cs", "namespace Shop\n{\n    public class Other { }\n}\n");
            var context = repo.Context();
            context.Config.Llm.Model = model;
            context.Backups.CurrentTurn = 1;
            return context;
        }

        static async Task<(string Output, string Text, int Count)> Write(string content, string model = "qwen3-8b", string? other = null)
        {
            using var repo = new TempRepo();
            var context = Open(repo, model);
            if (other is not null) repo.Write("Shop/OrderForm.Part.cs", other);
            var output = (await new WriteTool(Check).Run(context, new { path = "Shop/OrderForm.cs", content })).Output;
            return (output, repo.Read("Shop/OrderForm.cs").Replace("\r", ""), context.Stats[AgentStats.EditParametersKept]);
        }

        [Fact]
        public async Task Both_get_a_field_and_the_file_compiles()
        {
            var (output, text, count) = await Write(Form(Constructor + Click));
            Assert.Equal(Form("        private readonly string id;\n        private readonly decimal unitPrice;\n\n" +
                              Constructor.Replace("            Text", "            this.id = id;\n            this.unitPrice = unitPrice;\n            Text") + Click), text);
            Assert.Contains("\nNexaCoder also kept id and unitPrice of the constructor in a field, for the methods that use it: line 5: private readonly string id; line 6: private readonly decimal unitPrice; " +
                            "line 10: this.id = id; line 11: this.unitPrice = unitPrice; Do not write it again.", output);
            Assert.DoesNotContain("compile errors", output);
            Assert.Equal(1, count);
        }

        [Fact]
        public async Task An_edit_gets_them_too_and_shows_the_right_lines()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            repo.Write("Shop/OrderForm.cs", Form(Constructor + "\n        void Ok(string customer)\n        {\n        }\n"));
            await new ReadTool().Run(context, new { path = "Shop/OrderForm.cs" });
            var output = (await new EditTool(Check).Run(context, new { path = "Shop/OrderForm.cs", old_string = "customer)\n        {\n", new_string = "customer)\n        {\n            Result = customer + unitPrice;\n" })).Output;
            Assert.Contains("line 5: private readonly decimal unitPrice; line 9: this.unitPrice = unitPrice; Do not write it again.", output);
            Assert.Contains("   15|             Result = customer + unitPrice;\n", output);
            Assert.DoesNotContain("compile", output);
        }

        [Fact]
        public async Task What_the_model_wrote_of_it_is_not_written_twice()
        {
            var (_, text, _) = await Write(Form(Constructor.Replace("            Text", "            this.unitPrice = unitPrice;\n            Text") + "\n        void Ok() { Result = \"\" + this.unitPrice; }\n"));
            Assert.Contains("    {\n        private readonly decimal unitPrice;\n\n        public OrderForm", text);
            Assert.Equal(2, text.Split(new[] { "this.unitPrice = unitPrice;" }, System.StringSplitOptions.None).Length);

            (_, text, _) = await Write(Form("        private readonly string _name = \"\";\n\n" + Constructor + "\n        void More() { unitPrice += 1; }\n"));
            Assert.Contains("    {\n        private decimal unitPrice;\n        private readonly string _name", text);
        }

        [Theory]
        [InlineData("\n        void Ok() { Result = \"\"; }\n")] // not used
        [InlineData("\n        string id;\n        void Ok() { Result = id; }\n")] // there is one
        [InlineData("\n        void Ok(string id) { Result = id; }\n")]
        [InlineData("\n        static string Ok() => id;\n")]
        [InlineData("\n        string _copy = id;\n")]
        [InlineData("\n        public OrderForm() { }\n        void Ok() { Result = id; }\n")] // not every constructor gives it
        [InlineData("\n        void Ok() { Result = new Item { id = \"\" }.ToString(); }\n        class Item { }\n")]
        [InlineData("\n        class Inner { string Ok() => id; }\n")]
        public async Task Nothing_is_written_when_that_is_not_what_is_meant(string members)
        {
            var (output, text, count) = await Write(Form(Constructor + members));
            Assert.Equal(Form(Constructor + members), text);
            Assert.DoesNotContain("also kept", output);
            Assert.Equal(0, count);
        }

        [Fact]
        public async Task A_field_in_the_other_part_counts_and_a_large_model_is_left_alone()
        {
            Assert.Equal(0, (await Write(Form(Constructor + Click), other: "namespace Shop\n{\n    partial class OrderForm\n    {\n        string id;\n        decimal unitPrice;\n    }\n}\n")).Count);
            Assert.Equal(0, (await Write(Form(Constructor + Click), model: "gpt-5")).Count);
        }
    }
}
