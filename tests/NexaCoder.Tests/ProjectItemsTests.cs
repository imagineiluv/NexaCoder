using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A new source file is put into the classic project file, without which it is not compiled.</summary>
    public class ProjectItemsTests
    {
        const string Head = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n";

        static string Project(params string[] lines) => Head + "  <ItemGroup>\n" + string.Concat(lines.Select(l => "    " + l + "\n")) + "  </ItemGroup>\n</Project>\n";

        static string? Add(string project, string file) => ProjectItems.WithItem(project, @"C:\r\P\P.csproj", @"C:\r\P\" + file);

        [Fact]
        public void An_item_goes_to_its_place()
        {
            const string a = "<Compile Include=\"A.cs\" />", c = "<Compile Include=\"C.cs\" />", b = "<Compile Include=\"Sub\\B.cs\" />";
            Assert.Equal(Project(a, "<Compile Include=\"B.cs\" />", c), Add(Project(a, c), "B.cs"));
            Assert.Equal(Project(a, c, b), Add(Project(a, c), @"Sub\B.cs"));
            Assert.Null(Add(Project(a, b), "Sub/b.cs"));

            // Not sorted: at the end, also behind an item of several lines.
            Assert.Equal(Project(c, a, "<Compile Include=\"B.cs\" />"), Add(Project(c, a), "B.cs"));
            var form = new[] { c, "<Compile Include=\"B.Designer.cs\">", "  <DependentUpon>B.cs</DependentUpon>", "</Compile>" };
            Assert.Equal(Project(form.Append("<Compile Include=\"D.cs\" />").ToArray()), Add(Project(form), "D.cs"));

            // Not among links or the items of one configuration.
            var other = "  <ItemGroup Condition=\"'$(Configuration)' == 'Debug'\">\n    <Compile Include=\"Debug1.cs\" />\n    <Compile Include=\"Debug2.cs\" />\n  </ItemGroup>\n";
            var mixed = Project("<Compile Include=\"..\\Shared.cs\" />").Replace("</Project>", other + "</Project>");
            Assert.Equal(mixed.Replace("</Project>", "  <ItemGroup>\n    <Compile Include=\"A.cs\" />\n  </ItemGroup>\n</Project>"), Add(mixed, "A.cs"));
            Assert.Null(Add("<Project>", "A.cs"));
            Assert.Null(Add(Project(a), "$(X).cs"));
        }

        static async Task<(string Project, ToolResult Result, ToolContext Context)> CreateAsync(TempRepo repo, string project, string file = "tests/P/BTests.cs", bool auto = true)
        {
            repo.Write("tests/P/P.csproj", project.Replace("\n", "\r\n"), new UTF8Encoding(true));
            repo.Write("tests/P/A.cs", "class A { }\n");
            var context = repo.Context();
            context.Config.Agent.AutoAddToProject = auto;
            var result = await new WriteTool().Run(context, new { path = file, content = "class BTests { }\n" });
            return (repo.Read("tests/P/P.csproj"), result, context);
        }

        [Fact]
        public async Task A_new_file_is_added_to_the_project()
        {
            using var repo = new TempRepo();
            var (project, result, context) = await CreateAsync(repo, Project("<Compile Include=\"A.cs\" />"));
            Assert.Contains("NexaCoder also added it to tests/P/P.csproj", result.Output);
            Assert.Contains("    <Compile Include=\"A.cs\" />\r\n    <Compile Include=\"BTests.cs\" />\r\n", project);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(repo.Path_("tests/P/P.csproj")).Take(3).ToArray());
            Assert.Equal(1, context.Stats[AgentStats.EditAddedToProject]);

            // It is part of the change, so /undo takes it back.
            Assert.Equal(new[] { "BTests.cs", "P.csproj" }, context.Backups.Changes.Select(c => Path.GetFileName(c.Target)).OrderBy(n => n));
        }

        [Theory]
        [InlineData("<Compile Include=\"*.cs\" />", "tests/P/BTests.cs")]
        [InlineData("<Compile Include=\"BTests.cs\" />", "tests/P/BTests.cs")]
        [InlineData("<Compile Include=\"A.cs\" />", "tests/notes.txt")]
        [InlineData("<Compile Include=\"A.cs\" />", "other/B.cs")]
        public async Task Nothing_is_added_that_is_there_or_does_not_belong_there(string item, string file)
        {
            using var repo = new TempRepo();
            var (project, result, _) = await CreateAsync(repo, Project(item), file);
            Assert.Equal(Project(item).Replace("\n", "\r\n"), project);
            Assert.DoesNotContain("project", result.Output);
        }

        [Fact]
        public async Task Items_of_files_that_do_not_exist_are_left_out()
        {
            using var repo = new TempRepo();
            string Project(string items) => "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n  <ItemGroup>\n" + items + "  </ItemGroup>\n</Project>\n";
            const string Order = "    <Compile Include=\"Order.cs\" />\n";
            repo.Write("Shop/Shop.csproj", Project(Order + "    <Compile Include=\"Lost.cs\" />\n"));
            repo.Write("Shop/Order.cs", "class Order { }\n");
            repo.Write("Shop/Main.cs", "class Main { }\n");
            var context = repo.Context();
            async Task<ToolResult> Edit(string old, string text)
            {
                await new ReadTool().Run(context, new { path = "Shop/Shop.csproj" });
                return await new EditTool().Run(context, new { path = "Shop/Shop.csproj", old_string = old, new_string = text });
            }

            // Lost.cs was listed before: that is not for this edit to clean up.
            var result = await Edit(Order, Order + "    <Compile Include=\"OrderLine.cs\" />\n    <Compile Include=\"Main.cs\" />\n    <Compile Include=\"Main.Designer.cs\">\n      <DependentUpon>Main.cs</DependentUpon>\n    </Compile>\n    <Compile Include=\"Gen\\*.cs\" />\n");
            Assert.False(result.IsError, result.Output);
            Assert.Contains("NexaCoder left out the items of files that do not exist: OrderLine.cs, Main.Designer.cs are not in the folder of the project. If you need such a file, create it with write", result.Output);
            Assert.Equal(Project(Order + "    <Compile Include=\"Main.cs\" />\n    <Compile Include=\"Gen\\*.cs\" />\n    <Compile Include=\"Lost.cs\" />\n"), repo.Read("Shop/Shop.csproj"));

            // Nothing else in the change but another indentation.
            result = await Edit(Order, "  " + Order + "    <Compile Include=\"OrderStatus.cs\" />\n");
            Assert.True(result.IsError);
            Assert.StartsWith("ERROR: Shop/Shop.csproj was not changed: OrderStatus.cs is not in the folder of the project.", result.Output);
            Assert.Equal(2, context.Stats[AgentStats.EditNoSuchFile]);

            context.Config.Agent.AutoAddToProject = false;
            result = await Edit(Order, Order + "    <Compile Include=\"OrderStatus.cs\" />\n");
            Assert.Contains("OrderStatus.cs", repo.Read("Shop/Shop.csproj"));
        }

        [Fact]
        public async Task An_sdk_style_project_stays_as_it_is()
        {
            using var repo = new TempRepo();
            const string sdk = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup>\n</Project>\n";
            var (project, result, _) = await CreateAsync(repo, sdk);
            Assert.Equal(sdk.Replace("\n", "\r\n"), project);
            Assert.DoesNotContain("project", result.Output);
        }

        [Fact]
        public async Task When_it_is_not_added_the_model_is_told()
        {
            using var repo = new TempRepo();
            var (project, result, _) = await CreateAsync(repo, Project("<Compile Include=\"A.cs\" />"), auto: false);
            Assert.DoesNotContain("BTests", project);
            Assert.Contains("[note] No project file has it yet, so it is not compiled and tests in it do not run. Add <Compile Include=\"BTests.cs\" /> to tests/P/P.csproj.", result.Output);

            // Two projects in one folder: NexaCoder does not choose.
            using var two = new TempRepo();
            two.Write("tests/P/Q.csproj", Project("<Compile Include=\"A.cs\" />"));
            (project, result, _) = await CreateAsync(two, Project("<Compile Include=\"A.cs\" />"));
            Assert.DoesNotContain("BTests", project);
            Assert.Contains("to the one it belongs to: tests/P/P.csproj, tests/P/Q.csproj.", result.Output);
        }
    }
}
