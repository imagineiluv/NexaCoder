using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A second element where WPF takes one, and styles between the controls.</summary>
    public class XamlChildrenTests
    {
        const string Space = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";

        static string Window(string inside) => $"<Window {Space}>\n{inside}\n</Window>\n";

        [Theory]
        [InlineData("<DockPanel>\n</DockPanel>\n<TextBlock />",
            "  line 1: <Window> takes one element, and has 2 in it: <DockPanel> in line 2, <TextBlock> in line 4 (error MC3089). " +
            "Move <TextBlock> into the <DockPanel> of line 2, before its end tag. To show one on top of the other, put both into one new <Grid>.")]
        [InlineData("<Border><TextBlock /><Button /></Border>",
            "  line 2: <Border> takes one element, and has 2 in it: <TextBlock> in line 2, <Button> in line 2 (error MC3089). Put them into one <StackPanel> or <Grid>, and that into the <Border>.")]
        [InlineData("<Style TargetType=\"Button\" /><Grid />",
            "  line 1: <Window> takes one element, and has 2 in it: <Style> in line 2, <Grid> in line 2 (error MC3089). Move <Style> into <Window.Resources>...</Window.Resources>, as the first element in the <Window>.")]
        [InlineData("<Window.Resources /><Grid><TextBlock /><Button /></Grid>", null)] // a property is no element, and a Grid takes many
        [InlineData("<DockPanel />", null)]
        public void A_second_element_is_named(string inside, string? told) => Assert.Equal(told, XamlChildren.Find(Window(inside), Window("<Grid />")));

        [Fact]
        public void What_was_there_before_is_not_named() =>
            Assert.Null(XamlChildren.Find(Window("<Grid /><Border /><!-- new -->"), Window("<Grid /><Border />")));

        [Theory]
        [InlineData("<DockPanel><Style TargetType=\"Button\" /></DockPanel>",
            "<Style> stands in the <DockPanel> like a control, and the window throws an exception when it opens. Move it into <Window.Resources>...</Window.Resources>, as the first element in the <Window>.")]
        [InlineData("<Window.Resources>\n</Window.Resources><Grid>\n<SolidColorBrush x:Key=\"B\" /></Grid>",
            "<SolidColorBrush> stands in the <Grid> like a control, and the window throws an exception when it opens. Move it into the <Window.Resources> of line 2.")]
        [InlineData("<ScrollViewer><SolidColorBrush Color=\"Red\" /></ScrollViewer>", null)] // shows its name, and throws nothing
        [InlineData("<Window.Resources><Style TargetType=\"Button\" /></Window.Resources><Grid><Grid.Background><SolidColorBrush Color=\"Red\" /></Grid.Background></Grid>", null)]
        public async Task A_style_between_the_controls_is_named(string inside, string? told)
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>");
            repo.Write("App/Main.xaml", Window(inside));

            var found = await new SemanticEditCheck(new SemanticWorkspace()).XamlNamesAsync(repo.Root, repo.Context().Walker, repo.Path_("App/Main.xaml"), Window("<Grid />"), CancellationToken.None);

            if (told is null) Assert.Null(found);
            else Assert.EndsWith(": " + told, found);
        }

        [Fact]
        public async Task The_result_of_an_edit_says_so()
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>");
            repo.Write("App/Main.xaml", Window("    <DockPanel />"));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "App/Main.xaml" });

            var result = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "App/Main.xaml", old_string = "    <DockPanel />", new_string = "    <DockPanel />\n    <TextBlock />" });

            Assert.Contains("\nWARNING: the project does not build with this:\n  line 1: <Window> takes one element, and has 2 in it:", result.Output);
            Assert.Equal(1, context.Stats[AgentStats.EditXamlChildren]);
        }

        [Fact]
        public async Task The_tests_of_a_window_are_found_when_only_its_XAML_changed()
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>");
            repo.Write("App/Main.xaml", Window("    <DockPanel />"));
            repo.Write("App/Main.xaml.cs", "namespace App { public partial class Main { } }\n");
            repo.Write("App/Theme.xaml", $"<ResourceDictionary {Space} />\n");
            repo.Write("Tests/Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"../App/App.csproj\" /></ItemGroup></Project>");
            repo.Write("Tests/T.cs", "namespace T { class FactAttribute : System.Attribute { } public class MainTests { [Fact] public void Opens() { new App.Main(); } } }");
            var context = repo.Context();
            var edit = new EditTool();

            await new ReadTool().Run(context, new { path = "App/Theme.xaml" });
            await edit.Run(context, new { path = "App/Theme.xaml", old_string = " />", new_string = "></ResourceDictionary>" });
            Assert.Empty(await CheckToolRunner.RelatedAsync(new SemanticWorkspace(), context, CancellationToken.None)); // no class behind it

            await new ReadTool().Run(context, new { path = "App/Main.xaml" });
            await edit.Run(context, new { path = "App/Main.xaml", old_string = "<DockPanel />", new_string = "<Grid />" });
            Assert.Equal(new[] { "T.MainTests" }, await CheckToolRunner.RelatedAsync(new SemanticWorkspace(), context, CancellationToken.None));
        }
    }
}
