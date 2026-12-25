using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A request that says how something has to look in a window, and changes that are only about the data.</summary>
    public class AskedLookTests
    {
        const string Bold = "WPF 창(MainWindow)의 주문 목록에서, 저장하지 않은 주문의 줄을 굵은 글씨(Bold)로 보여 주세요.";

        [Theory]
        [InlineData(Bold, "src/Row.cs", "class Row { public bool IsChanged => true; }",
            "The request wants something to show \"굵은 글씨(Bold)로\" in MainWindow, and nothing that was changed is about how it looks: src/MainWindow.xaml is as it was. " +
            "A property in the code shows nothing until the XAML uses it. Read src/MainWindow.xaml and make that change there.")]
        [InlineData("수량이 1보다 작으면 MainWindow의 수량 칸 가까이에 \"1 이상\"을 빨간 글씨로 보여 줍니다.", "src/Row.cs", "class Row { }", "\"빨간 글씨로\" in MainWindow")]
        [InlineData("MainWindow에서 고친 줄의 배경을 노란색으로 바꿔 주세요.", "src/Row.cs", "class Row { }", "\"노란색으로\" in MainWindow")]
        [InlineData("Show the changed rows in bold in MainWindow.", "src/Row.cs", "class Row { }", "\"in bold\" in MainWindow")]
        [InlineData("MainForm의 합계를 빨간색으로 보여 주세요.", "src/Row.cs", "class Row { }", "src/MainForm.Designer.cs is as it was. Read src/MainForm.Designer.cs")]
        [InlineData("MainForm의 합계를 빨간색으로 보여 주세요.", "src/MainForm.cs", "class MainForm { void A() { total.ForeColor = Color.Red; } }", null)]
        [InlineData(Bold, "src/MainWindow.xaml", "<Window xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Grid /></Window>", null)]
        [InlineData(Bold, "src/Theme.xaml", "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" />", null)]
        [InlineData("MainWindow의 빨간 버튼을 누르면 저장이 안 됩니다. 고쳐 주세요.", "src/Row.cs", "class Row { }", null)] // which button
        [InlineData("보고서의 합계를 굵게 해 주세요.", "src/Row.cs", "class Row { }", null)] // no window by its name
        public async Task The_review_names_a_look_that_no_change_makes(string request, string path, string content, string? told)
        {
            using var repo = new TempRepo();
            repo.Write("src/MainWindow.xaml", "<Window xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" />");
            repo.Write("src/MainForm.Designer.cs", "partial class MainForm { }");
            var config = new NexaConfig();
            config.Build.Verify = "off";
            var llm = new ScriptedLlm();
            if (System.IO.File.Exists(repo.Path_(path))) llm.ThenCall("read", new { path });
            llm.ThenCall("write", new { path, content = content + "\n" });
            for (int i = 0; i < 5; i++) llm.ThenAnswer("OK");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new WriteTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            var review = llm.Requests.SelectMany(r => r.Messages).FirstOrDefault(m => m.Content?.StartsWith("[review]") == true)?.Content ?? "";
            if (told is null) Assert.DoesNotContain("about how it looks", review);
            else Assert.Contains(told, review);
            Assert.Equal(told is null ? 0 : 1, agent.Context.Stats[AgentStats.ReviewNoLook]);
        }
    }
}
