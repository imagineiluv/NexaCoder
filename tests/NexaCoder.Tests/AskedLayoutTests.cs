using NexaCoder.Core.Agent;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Requests for sizes and gaps, and changes with the wrong property.</summary>
    public class AskedLayoutTests
    {
        const string Grow = "창(MainForm)을 키워도 표가 그대로입니다. 창 크기를 바꾸면 표가 함께 커지고, 버튼은 오른쪽 아래에 붙어 있게 해 주세요.";
        const string Buttons = "버튼 세 개의 크기가 제각각입니다. 너비와 높이가 같고, 버튼 사이 간격은 8로 같아야 합니다.";
        const string Told = "The request wants something to grow with the window, and nothing does: every Anchor in src/Changed.cs (the first is in line 2) holds a control at one side, so it keeps its size.";
        const string Inside = "The request speaks of the space between controls, and the change sets Padding: that is the space inside of a control";
        const string Least = "The request wants the same size, and the change sets MinWidth and MinHeight: a control with a longer text still gets larger than the others. Set Width and Height.";

        static string? Missing(string request, string file, string content, string? before = null)
        {
            using var repo = new TempRepo();
            repo.Write(file, content);
            if (before is not null) repo.Write("before.txt", before);
            return AskedLayout.Missing(request, new[] { new ChangedFile(repo.Path_(file), before is null ? null : repo.Path_("before.txt"), new[] { 1 }) }, repo.Context());
        }

        [Theory]
        [InlineData(Grow, "grid.Anchor = System.Windows.Forms.AnchorStyles.Top | System.Windows.Forms.AnchorStyles.Left;\nok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;", Told)]
        [InlineData("When the window is resized, the table must grow with it.", "grid.Anchor = ((AnchorStyles)((AnchorStyles.Top | AnchorStyles.Left)));", Told)]
        [InlineData(Grow, "grid.Anchor = ((System.Windows.Forms.AnchorStyles)((((System.Windows.Forms.AnchorStyles.Top | System.Windows.Forms.AnchorStyles.Bottom)\n | System.Windows.Forms.AnchorStyles.Left)\n | System.Windows.Forms.AnchorStyles.Right)));", null)]
        [InlineData(Grow, "grid.Dock = DockStyle.Fill;\nok.Anchor = AnchorStyles.Right;", null)]
        [InlineData(Grow, "grid.Anchor = AnchorStyles.Left;\nResize += (s, e) => grid.Width = Width - 20;", null)]
        [InlineData(Grow, "grid.Anchor = sides;", null)] // not known
        [InlineData(Grow, "int a;", null)]
        [InlineData("창 크기를 바꿔도 버튼은 오른쪽 아래에 붙어 있게 해 주세요.", "ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;", null)]
        [InlineData("재고가 늘어나면 창을 닫아 주세요.", "ok.Anchor = AnchorStyles.Right;", null)]
        public void Something_has_to_grow_with_the_window(string request, string code, string? told) => Check(told, Missing(request, "src/Changed.cs", "\n" + code + "\n"));

        [Theory]
        [InlineData(Buttons, "<Setter Property=\"MinWidth\" Value=\"80\" />\n<Setter Property=\"MinHeight\" Value=\"24\" />\n<Setter Property=\"Padding\" Value=\"8\" />", "", Inside)]
        [InlineData(Buttons, "<Setter Property=\"MinWidth\" Value=\"80\" />\n<Setter Property=\"MinHeight\" Value=\"24\" />\n<Setter Property=\"Padding\" Value=\"8\" />", "", Least)]
        [InlineData(Buttons, "<Button Width=\"80\" Height=\"24\" />", "<Button Margin=\"4,0,0,0\" />", "takes Margin out and sets none: they touch each other now.")]
        [InlineData(Buttons, "<Button Width=\"80\" Height=\"24\" Margin=\"8,0,0,0\" Padding=\"2\" MinWidth=\"20\" />", "<Button Margin=\"4,0,0,0\" />", null)]
        [InlineData(Buttons, "<TextBlock Text=\"a\" />", "<TextBlock />", null)]
        [InlineData("버튼의 안쪽 여백을 8로 해 주세요.", "<Button Padding=\"8\" MinWidth=\"80\" />", "<Button />", null)]
        public void Gaps_and_equal_sizes_in_xaml(string request, string xaml, string before, string? told) => Check(told, Missing(request, "src/Theme.xaml", xaml + "\n", before + "\n"));

        [Fact]
        public void What_was_there_before_is_not_the_change()
        {
            const string old = "<Setter Property=\"Padding\" Value=\"8\" />\n<Setter Property=\"MinWidth\" Value=\"80\" />\n";
            Assert.Null(Missing(Buttons, "src/Theme.xaml", old + "<Setter Property=\"Foreground\" Value=\"White\" />\n", old));
            Assert.Null(Missing(Grow, "tests/WindowTests.cs", "grid.Anchor = AnchorStyles.Left;\n"));
        }

        static void Check(string? told, string? text)
        {
            if (told is null) Assert.Null(text);
            else Assert.Contains(told, text);
        }
    }
}
