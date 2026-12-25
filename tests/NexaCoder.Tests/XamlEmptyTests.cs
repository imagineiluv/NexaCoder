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
    /// <summary>A property element without a value is good XML, and the build refuses it.</summary>
    public class XamlEmptyTests
    {
        const string Space = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";

        static string Control(string inside) => $"<UserControl {Space}>\n    {inside}\n    <Grid />\n</UserControl>\n";

        [Theory]
        [InlineData("<UserControl.DataContext><!-- inherited --></UserControl.DataContext>",
            "  line 2: <UserControl.DataContext> has no value in it (error MC3063). Take the element out: without it a control has the DataContext of the window or control it is in.")]
        [InlineData("<UserControl.DataContext />",
            "  line 2: <UserControl.DataContext> has no value in it (error MC3026). Take the element out: without it a control has the DataContext of the window or control it is in.")]
        [InlineData("<UserControl.Style>\n    </UserControl.Style>", "  line 2: <UserControl.Style> has no value in it (error MC3063). Take the element out, or write its value.")]
        [InlineData("<UserControl.Resources></UserControl.Resources>", null)] // a list may be empty
        [InlineData("<UserControl.Triggers />", null)]
        [InlineData("<UserControl.ToolTip>저장</UserControl.ToolTip>", null)]
        [InlineData("<UserControl.Background><SolidColorBrush Color=\"Red\" /></UserControl.Background>", null)]
        public void Only_a_property_with_one_value_needs_it(string inside, string? told) => Assert.Equal(told, XamlEmpty.Find(Control(inside), null));

        [Fact]
        public void What_was_there_before_is_not_named() =>
            Assert.Null(XamlEmpty.Find(Control("<UserControl.Style></UserControl.Style><Label />"), Control("<UserControl.Style></UserControl.Style>")));

        [Fact]
        public async Task The_result_of_a_write_says_so()
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>");
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenCall("write", new { path = "App/Buttons.xaml", content = Control("<UserControl.DataContext></UserControl.DataContext>") });
            for (int i = 0; i < 4; i++) llm.ThenAnswer("Done.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool(new SemanticEditCheck(new SemanticWorkspace()))), context, new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync("Add a control with the buttons.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("\nWARNING: the project does not build with this:\n  line 2: <UserControl.DataContext> has no value in it (error MC3063).", agent.Session.History.First(m => m.ToolName == "write").Content);
            Assert.Equal(1, context.Stats[AgentStats.EditXamlEmpty]);
        }
    }
}
