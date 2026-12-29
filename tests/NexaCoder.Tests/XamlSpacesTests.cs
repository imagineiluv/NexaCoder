using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The xmlns declarations a model leaves out of XAML, or writes with an address that nothing has.</summary>
    public class XamlSpacesTests
    {
        const string P = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"";
        const string X = "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";
        const string Mc = "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"";
        const string D = "xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"";
        const string Local = "xmlns:local=\"clr-namespace:App\"";

        static string? Find(string type) => type switch { "Buttons" => "clr-namespace:App", "Money" => "clr-namespace:App.Core;assembly=App.Core", _ => null };

        [Theory]
        [InlineData("<Window " + P + "><local:Buttons /></Window>", "<Window " + P + " " + Local + "><local:Buttons /></Window>",
            Local + " was missing in the first element, and is there now")]
        [InlineData("<Window x:Class=\"App.Main\"\n        " + P + "\n        " + X + "\n        Title=\"A\"><local:Buttons /></Window>",
            "<Window x:Class=\"App.Main\"\n        " + P + "\n        " + X + "\n        " + Local + "\n        Title=\"A\"><local:Buttons /></Window>",
            Local + " was missing in the first element, and is there now")]
        [InlineData("<Window " + P + " " + X + "><core:Money.Style><Style TargetType=\"{x:Type core:Money}\" /></core:Money.Style></Window>",
            "<Window " + P + " " + X + " xmlns:core=\"clr-namespace:App.Core;assembly=App.Core\"><core:Money.Style><Style TargetType=\"{x:Type core:Money}\" /></core:Money.Style></Window>",
            "xmlns:core=\"clr-namespace:App.Core;assembly=App.Core\" was missing in the first element, and is there now")]
        [InlineData("<Window " + P + "><sys:Int32>1</sys:Int32></Window>", "<Window " + P + " xmlns:sys=\"clr-namespace:System;assembly=mscorlib\"><sys:Int32>1</sys:Int32></Window>",
            "xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" was missing in the first element, and is there now")]
        // The class is not written yet: the declaration is right all the same, and the build says the rest.
        [InlineData("<Window x:Class=\"App.Main\" " + P + " " + X + "><local:NotYet /></Window>", "<Window x:Class=\"App.Main\" " + P + " " + X + " " + Local + "><local:NotYet /></Window>",
            Local + " was missing in the first element, and is there now; there is no class NotYet in the code yet, so create it")]
        [InlineData("<UserControl " + P + " " + X + " xmlns:mc=\"http://schemas.openfx.org/winfx/2006/xaml\" " + D + " mc:Ignorable=\"d\" />",
            "<UserControl " + P + " " + X + " " + Mc + " " + D + " mc:Ignorable=\"d\" />", "xmlns:mc has the address \"http://schemas.openxmlformats.org/markup-compatibility/2006\"")]
        [InlineData("<UserControl " + P + " " + X + " mc:Ignorable=\"d\" d:DesignHeight=\"30\" />", "<UserControl " + P + " " + X + " " + Mc + " " + D + " mc:Ignorable=\"d\" d:DesignHeight=\"30\" />",
            Mc + " and " + D + " were missing in the first element, and are there now")]
        [InlineData("<!-- a --><Grid><local:Buttons /></Grid>", "<!-- a --><Grid " + P + " " + Local + "><local:Buttons /></Grid>", P + " and " + Local + " were missing in the first element, and are there now")]
        public void What_is_missing_or_wrong_is_put_right(string text, string expected, string what)
        {
            Assert.True(XamlSpaces.MayNeed(text));
            var (updated, done) = XamlSpaces.Repair(text, null, isWpf: true, Find)!.Value;
            Assert.Equal(expected, updated);
            Assert.Equal(what, done);
            Assert.Empty(XmlChecker.Errors(updated));
            Assert.Null(XamlSpaces.Repair(updated, null, isWpf: true, Find));
        }

        [Theory]
        [InlineData("<Window " + P + " " + X + " " + Local + "><local:Buttons x:Name=\"A\" /></Window>")]
        [InlineData("<Window " + P + "><Grid><b:Buttons xmlns:b=\"clr-namespace:App\" /></Grid></Window>")] // declared where it is used
        [InlineData("<Window " + P + "><other:Unknown /></Window>")] // nobody knows where it is: the refusal says that the prefix is missing
        [InlineData("<Window " + P + "><TextBlock Text=\"{Binding Time, StringFormat=HH:mm}\" /></Window>")]
        [InlineData("<ContentPage xmlns=\"http://schemas.microsoft.com/dotnet/2021/maui\"><local:Buttons /></ContentPage>")]
        [InlineData("<Window xmlns=\"https://github.com/avaloniaui\"><local:Buttons /></Window>")]
        [InlineData("<Window " + P + " xmlns:d=\"http://schemas.mycompany.com/drawing\" xmlns:x=\"http://schemas.microsoft.com/winfx/2009/xaml\"><d:Line /></Window>", true)]
        [InlineData("<Window " + P + "><Grid><local:Buttons /></Window>")] // no XML for another reason
        public void The_rest_stays(string text, bool isKnownLimit = false)
        {
            var done = XamlSpaces.Repair(text, null, isWpf: true, Find);
            if (isKnownLimit) Assert.Equal("xmlns:d has the address \"http://schemas.microsoft.com/expression/blend/2008\"", done!.Value.What);
            else Assert.Null(done);
        }

        [Fact]
        public async Task An_edit_that_uses_a_control_gets_its_namespace()
        {
            using var repo = Repo();
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "App/Main.xaml" });

            var result = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "App/Main.xaml", old_string = "    <Grid />\n", new_string = "    <local:Buttons />\n" });

            Assert.False(result.IsError, result.Output);
            Assert.Contains("NexaCoder also put the namespaces of the XAML right: " + Local + " was missing in the first element, and is there now.", result.Output);
            Assert.Contains("\n    5|     <local:Buttons />", result.Output); // the snippet shows the edit, one line further down
            Assert.Equal("<Window x:Class=\"App.Main\"\n        " + P + "\n        " + X + "\n        " + Local + ">\n    <local:Buttons />\n</Window>\n", repo.Read("App/Main.xaml"));
            Assert.Equal(1, context.Stats[AgentStats.EditXamlSpaces]);
        }

        [Fact]
        public async Task Without_autoUsing_the_edit_is_refused_as_before()
        {
            using var repo = Repo();
            var config = new NexaConfig();
            config.Agent.AutoUsing = false;
            var context = repo.Context(config: config);
            await new ReadTool().Run(context, new { path = "App/Main.xaml" });

            var result = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "App/Main.xaml", old_string = "    <Grid />\n", new_string = "    <local:Buttons />\n" });

            Assert.True(result.IsError);
            Assert.Contains("it would not be valid XML", result.Output);
        }

        [Fact]
        public async Task A_new_file_gets_them_too()
        {
            using var repo = Repo();
            var context = repo.Context();

            var result = await new WriteTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "App/Panel.xaml", content = $"<UserControl {P} {X} mc:Ignorable=\"d\">\n    <local:Buttons />\n</UserControl>\n" });

            Assert.False(result.IsError, result.Output);
            Assert.Equal($"<UserControl {P} {X} {Mc} {D} {Local} mc:Ignorable=\"d\">\n    <local:Buttons />\n</UserControl>\n", repo.Read("App/Panel.xaml"));
        }

        static TempRepo Repo()
        {
            var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>");
            repo.Write("App/Buttons.cs", "namespace App { public class Buttons { } }\n");
            repo.Write("App/Main.xaml", "<Window x:Class=\"App.Main\"\n        " + P + "\n        " + X + ">\n    <Grid />\n</Window>\n");
            return repo;
        }
    }
}
