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
    /// <summary>A name in the request that no file has when the model says that it is done.</summary>
    public class AskedNamesTests
    {
        const string Rows = "주문 표를 바꿔 주세요.\n- 수량은 오른쪽 맞춤\n- 40,000원 이상인 주문은 줄 배경을 LightYellow로 표시";

        static async Task<(string Review, int Count)> Run(string request, string content, string before = "class Grid { }\n")
        {
            using var repo = new TempRepo();
            repo.Write("src/Grid.cs", before);
            repo.Write("src/Theme.xaml", "<ResourceDictionary><Color x:Key=\"RowColor\" /></ResourceDictionary>");
            repo.Write("docs/notes.md", "LightYellow, OrderCsv");
            var config = new NexaConfig();
            config.Build.Verify = "off";
            var llm = new ScriptedLlm();
            llm.ThenCall("read", new { path = "src/Grid.cs" });
            llm.ThenCall("write", new { path = "src/Grid.cs", content });
            for (int i = 0; i < 5; i++) llm.ThenAnswer("OK");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new WriteTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);
            return (llm.Requests.SelectMany(r => r.Messages).FirstOrDefault(m => m.Content?.StartsWith("[review]") == true)?.Content ?? "", agent.Context.Stats[AgentStats.ReviewNoName]);
        }

        [Fact]
        public async Task The_review_names_what_no_file_has()
        {
            var (review, count) = await Run(Rows, "class Grid { int right; }\n");
            Assert.Contains("The request names LightYellow, and no file has it: that part is not in the code, whatever was said about it (\"- 40,000원 이상인 주문은 줄 배경을 LightYellow로 표시\"). " +
                            "Code that stands in an answer is in no file. Make that change with edit or replace_symbol.", review);
            Assert.Equal(1, count);
        }

        [Theory]
        [InlineData(Rows, "class Grid { object c = Color.LightYellow; }\n", "class Grid { }\n")]
        [InlineData("RowColor를 쓰게 바꿔 주세요.", "class Grid { int a; }\n", "class Grid { }\n")] // in another file
        [InlineData("OldTotal을 지워 주세요.", "class Grid { }\n", "class Grid { int OldTotal; }\n")] // it was to go
        [InlineData("InvalidOperationException이 납니다. 고쳐 주세요.", "class Grid { int a; }\n", "class Grid { }\n")]
        public async Task What_is_there_or_was_there_is_not_named(string request, string content, string before) => Assert.Equal(0, (await Run(request, content, before)).Count);

        [Theory]
        [InlineData("칸마다 이름표(Label)를 둡니다. 수량은 NumericUpDown, 확인은 Button입니다.", "The request asks for Label, NumericUpDown, and the new window has none (src/OrderForm.cs): \"칸마다 이름표(Label)를 둡니다. 수량은 NumericUpDown, 확인은 Button입니다.\". Add what is missing, and make room for it.")]
        [InlineData("Button 하나만 둡니다. Label은 두지 말고 TextBox 없이 만들어 주세요.", null)]
        [InlineData("src/MainForm.cs(3,4): error CS0103: Label\nerror CS0246: Slider", null)]
        [InlineData("Add a button and a label.", null)]
        public void The_controls_of_a_new_window_are_looked_for_in_it(string request, string? expected)
        {
            using var repo = new TempRepo();
            repo.Write("src/MainForm.cs", "class MainForm : Form { Label total = new Label(); }\n");
            repo.Write("src/OrderForm.cs", "class OrderForm : Form { System.Windows.Forms.Button ok = new System.Windows.Forms.Button(); }\n");
            var context = repo.Context();
            string? Missing(string? original, string file = "src/OrderForm.cs") => AskedNames.MissingControls(request, new[] { new ChangedFile(repo.Path_(file), original, new[] { 1 }) }, context);

            Assert.Equal(expected, Missing(null));
            Assert.Null(Missing(repo.Path_("src/MainForm.cs"))); // a window that was there before
            repo.Write("src/Order.cs", "class Order { }\n");
            Assert.Null(Missing(null, "src/Order.cs")); // no window
        }

        [Theory]
        [InlineData("`OrderCsv` 클래스에 `string Write(IEnumerable<OrderLine> lines)`", "OrderCsv,OrderLine")]
        [InlineData("Inventory.TryRemove로 바꿔 주세요", "TryRemove")]
        [InlineData("배경을 LightYellow로, 글씨는 DarkRed로", "LightYellow,DarkRed")]
        [InlineData("마지막 예외를 그대로 던집니다(AggregateException으로 감싸지 않습니다)", "")]
        [InlineData("StringBuilder 없이 써 주세요. DataTable 대신 OrderList를 씁니다.", "OrderList")]
        [InlineData("Write it without LinqKit, and not with AutoMapper.", "")]
        [InlineData("창을 열면 오류가 납니다.\nSystem.Windows.Markup.XamlParseException: 'System.Windows.StaticResourceExtension'에서 예외가 발생했습니다.\n   위치: System.Windows.FrameworkElement.FindResource(Object key)\nRowBrush를 찾게 해 주세요.", "RowBrush")]
        [InlineData("빌드가 안 됩니다.\nsrc/Shop/Cart.cs(9,37): error CS0246: OrderBasket 형식을 찾을 수 없습니다.", "")]
        [InlineData("WinForms 창을 GitHub의 예제처럼 고쳐 주세요. Total은 그대로 둡니다. CSV와 XML", "")]
        public void Only_names_that_are_wanted_count(string request, string names) => Assert.Equal(names, string.Join(",", AskedNames.In(request)));
    }
}
