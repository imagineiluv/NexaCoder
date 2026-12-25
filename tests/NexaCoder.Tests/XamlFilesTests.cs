using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>XAML and resource files get what C# files get: a place in the classic project file, and no change that breaks them.</summary>
    public class XamlFilesTests
    {
        const string Project = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n" +
            "  <ItemGroup>\n    <Reference Include=\"{0}\" />\n  </ItemGroup>\n  <ItemGroup>\n    <Compile Include=\"A.cs\" />\n  </ItemGroup>\n  <Import Project=\"X.targets\" />\n</Project>\n";
        const string Control = "<UserControl xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">\n    <Grid>\n        <Button Content=\"A\" />\n    </Grid>\n</UserControl>\n";
        const string Page = "    <Page Include=\"{0}\">\n      <Generator>MSBuild:Compile</Generator>\n      <SubType>Designer</SubType>\n    </Page>\n";

        static async Task<string> CreateAsync(TempRepo repo, string path, string content)
        {
            var result = await new WriteTool().Run(repo.Context(), new { path, content });
            Assert.False(result.IsError, result.Output);
            return result.Output;
        }

        [Fact]
        public async Task A_new_xaml_file_becomes_a_page_of_a_wpf_project()
        {
            using var repo = new TempRepo();
            var project = string.Format(Project, "PresentationFramework");
            repo.Write("App/App.csproj", project);
            Assert.Contains("also added it to App/App.csproj", await CreateAsync(repo, "App/Views/Orders.xaml", Control));
            var one = project.Replace("  <Import", "  <ItemGroup>\n" + string.Format(Page, "Views\\Orders.xaml") + "  </ItemGroup>\n  <Import");
            Assert.Equal(one, repo.Read("App/App.csproj"));

            // The next one goes beside it, and its code goes under it.
            await CreateAsync(repo, "App/Views/Lines.xaml", Control);
            await CreateAsync(repo, "App/Views/Lines.xaml.cs", "class Lines { }\n");
            Assert.Equal(one.Replace(string.Format(Page, "Views\\Orders.xaml"), string.Format(Page, "Views\\Lines.xaml") + string.Format(Page, "Views\\Orders.xaml"))
                .Replace("\"A.cs\" />\n", "\"A.cs\" />\n    <Compile Include=\"Views\\Lines.xaml.cs\">\n      <DependentUpon>Lines.xaml</DependentUpon>\n    </Compile>\n"), repo.Read("App/App.csproj"));
        }

        [Fact]
        public async Task A_resource_file_goes_under_its_form()
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", string.Format(Project, "System.Windows.Forms"));
            repo.Write("App/OrderForm.cs", "class OrderForm { }\n");
            await CreateAsync(repo, "App/OrderForm.resx", "<root />\n");
            Assert.Contains("  <ItemGroup>\n    <EmbeddedResource Include=\"OrderForm.resx\">\n      <DependentUpon>OrderForm.cs</DependentUpon>\n    </EmbeddedResource>\n  </ItemGroup>\n", repo.Read("App/App.csproj"));
        }

        [Theory]
        [InlineData("System.Windows.Forms", "")] // XAML that is not WPF's
        [InlineData("PresentationFramework", "<Page Include=\"**\\*.xaml\" />")]
        [InlineData("PresentationFramework", "<Resource Include=\"Orders.xaml\" />")]
        public async Task Nothing_is_added_that_is_there_or_does_not_belong_there(string reference, string item)
        {
            using var repo = new TempRepo();
            var project = string.Format(Project, reference).Replace("<Compile Include=\"A.cs\" />", "<Compile Include=\"A.cs\" />" + item);
            repo.Write("App/App.csproj", project);
            Assert.DoesNotContain("project", await CreateAsync(repo, "App/Orders.xaml", Control));
            Assert.Equal(project, repo.Read("App/App.csproj"));
        }

        [Fact]
        public async Task When_it_is_not_added_the_model_is_told_the_item()
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", string.Format(Project, "PresentationFramework"));
            var context = repo.Context();
            context.Config.Agent.AutoAddToProject = false;
            var result = await new WriteTool().Run(context, new { path = "App/Orders.xaml", content = Control });
            Assert.Contains("[note] No project file has it yet, so it is not part of the program. Add <Page Include=\"Orders.xaml\"><Generator>MSBuild:Compile</Generator><SubType>Designer</SubType></Page> to App/App.csproj.", result.Output);
        }

        [Fact]
        public async Task An_edit_that_breaks_the_xml_is_refused()
        {
            using var repo = new TempRepo();
            repo.Write("Orders.xaml", Control);
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Orders.xaml" });
            var broken = await new EditTool().Run(context, new { path = "Orders.xaml", old_string = "        <Button Content=\"A\" />", new_string = "        <StackPanel>\n            <Button Content=\"A\" />" });
            Assert.StartsWith("ERROR: Orders.xaml was not changed: after the change it would not be valid XML.\n  line 5, col 7: XML ", broken.Output);
            Assert.Contains("    4|             <Button Content=\"A\" />\n    5|     </Grid>\n    6| ", broken.Output.Replace("    3|         <StackPanel>\n", ""));
            Assert.Contains("Look for a tag that is not closed", broken.Output);
            Assert.Equal(Control, repo.Read("Orders.xaml"));

            var good = await new EditTool().Run(context, new { path = "Orders.xaml", old_string = "Content=\"A\"", new_string = "Content=\"B\"" });
            Assert.False(good.IsError, good.Output);
            Assert.Contains("is not valid XML", (await new WriteTool().Run(context, new { path = "New.xaml", content = "<Grid Margin=\"1\" Margin=\"2\" />" })).Output);
        }

        [Fact]
        public void A_file_that_is_broken_already_can_be_changed()
        {
            Assert.Empty(SyntaxChecker.NewErrors("a.xaml", "<Grid>", "<Grid><Button />"));
            Assert.Single(SyntaxChecker.NewErrors("a.xaml", "<Grid />", "<Grid><Button />"));
            Assert.Empty(SyntaxChecker.NewErrors("a.txt", "<Grid />", "<Grid><Button />"));
        }

        [Fact]
        public async Task Lines_that_a_xaml_edit_repeats_are_written_once()
        {
            using var repo = new TempRepo();
            repo.Write("Orders.xaml", Control);
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Orders.xaml" });
            var result = await new EditTool().Run(context, new { path = "Orders.xaml", old_string = "        <Button Content=\"A\" />", new_string = "        <Button Content=\"A\" />\n        <Button Content=\"B\" />\n    </Grid>" });
            Assert.False(result.IsError, result.Output);
            Assert.Equal(Control.Replace("\"A\" />\n", "\"A\" />\n        <Button Content=\"B\" />\n"), repo.Read("Orders.xaml"));
        }
    }
}
