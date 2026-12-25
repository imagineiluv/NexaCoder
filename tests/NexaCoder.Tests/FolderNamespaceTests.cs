using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>OrderForm.cs without a namespace, beside files that are all in Desk.WinForms.</summary>
    public class FolderNamespaceTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Note = "NexaCoder also put the code into namespace Desk.WinForms, which it was written without. Leave it there.";
        const string Plain = "using System;\n\n/// <summary>An order.</summary>\npublic partial class OrderForm\n{\n    public int Count;\n}\n";
        const string Put = "using System;\n\nnamespace Desk.WinForms\n{\n    /// <summary>An order.</summary>\n    public partial class OrderForm\n    {\n        public int Count;\n    }\n}\n";

        static TempRepo Repo(params string[] files)
        {
            var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            for (int i = 0; i + 1 < files.Length; i += 2) repo.Write("App/" + files[i], files[i + 1]);
            return repo;
        }

        static async Task<(string Output, string Text, ToolContext Context)> Write(TempRepo repo, string content, NexaConfig? config = null, string path = "App/OrderForm.cs")
        {
            var context = repo.Context(config: config);
            var result = await new WriteTool(Check).Run(context, new { path, content });
            Assert.False(result.IsError, result.Output);
            return (result.Output, repo.Read(path).Replace("\r", ""), context);
        }

        static string In(string name, string type) => $"namespace {name}\n{{\n    {type} {{ }}\n}}\n";

        [Fact]
        public async Task A_new_file_gets_the_namespace_of_its_folder()
        {
            using var repo = Repo("MainForm.cs", In("Desk.WinForms", "class MainForm"), "Info.cs", "[assembly: System.CLSCompliant(true)]\n", "Program.cs", "System.Console.WriteLine();\n");
            var (output, text, context) = await Write(repo, Plain);
            Assert.Equal(Put, text);
            Assert.Contains(Note, output);
            Assert.Equal(1, context.Stats[AgentStats.EditNamespace]);
        }

        [Fact]
        public async Task The_other_half_of_the_class_decides()
        {
            using var repo = Repo("OrderForm.Designer.cs", In("Desk.WinForms", "partial class OrderForm"), "Other.cs", In("Desk.Other", "class Other"));
            Assert.Equal(Put, (await Write(repo, Plain)).Text);
        }

        [Fact]
        public async Task Without_usings_and_with_a_text_of_several_lines()
        {
            using var repo = Repo("MainForm.cs", In("Desk.WinForms", "class MainForm"));
            var (_, text, _) = await Write(repo, "class OrderForm\n{\n    string a = @\"one\ntwo\n\";\n\n    string B(int n) => $@\"three\n{n}\nfour\";\n}");
            Assert.Equal("namespace Desk.WinForms\n{\n    class OrderForm\n    {\n        string a = @\"one\ntwo\n\";\n\n        string B(int n) => $@\"three\n{n}\nfour\";\n    }\n}\n", text);
        }

        [Fact]
        public async Task A_namespace_for_the_whole_file_is_written_so()
        {
            using var repo = Repo("MainForm.cs", "namespace Desk.WinForms;\n\nclass MainForm { }\n");
            Assert.Equal("using System;\n\nnamespace Desk.WinForms;\n\n/// <summary>An order.</summary>\npublic partial class OrderForm\n{\n    public int Count;\n}\n", (await Write(repo, Plain)).Text);
        }

        [Fact]
        public async Task A_file_that_is_written_again_keeps_its_own()
        {
            using var repo = Repo("OrderForm.cs", Put, "Other.cs", In("Desk.Other", "class Other"));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "App/OrderForm.cs" });
            var result = await new WriteTool(Check).Run(context, new { path = "App/OrderForm.cs", content = Plain.Replace("Count", "Total"), confirm_removal = true });
            Assert.Contains(Note, result.Output);
            Assert.Equal(Put.Replace("Count", "Total"), repo.Read("App/OrderForm.cs").Replace("\r", ""));
        }

        [Theory]
        [InlineData("namespace Desk\n{\n    class OrderForm { }\n}\n")] // has one
        [InlineData("System.Console.WriteLine();\n")]
        [InlineData("[assembly: System.CLSCompliant(true)]\n")]
        [InlineData("#if DEBUG\nclass OrderForm { }\n#endif\n")]
        [InlineData("// nothing yet\n")]
        public async Task Other_files_stay_as_they_are(string content)
        {
            using var repo = Repo("MainForm.cs", In("Desk.WinForms", "class MainForm"));
            var (output, text, _) = await Write(repo, content);
            Assert.Equal(content, text);
            Assert.DoesNotContain("into namespace", output);
        }

        [Fact]
        public async Task So_does_one_in_a_folder_that_does_not_tell()
        {
            foreach (var files in new[] { new string[0], new[] { "A.cs", In("Desk.A", "class A"), "B.cs", In("Desk.B", "class B") }, new[] { "A.cs", In("Desk.A", "class A"), "B.cs", "class B { }\n" } })
            {
                using var repo = Repo(files);
                Assert.Equal(Plain, (await Write(repo, Plain)).Text);
            }

            var config = new NexaConfig();
            config.Agent.AutoUsing = false;
            using var off = Repo("MainForm.cs", In("Desk.WinForms", "class MainForm"));
            Assert.Equal(Plain, (await Write(off, Plain, config)).Text);
        }
    }
}
