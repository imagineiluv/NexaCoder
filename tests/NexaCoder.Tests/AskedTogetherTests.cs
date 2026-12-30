using System.Linq;
using NexaCoder.Core.Agent;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"수량과 금액은 오른쪽 맞춤", and one of the two was done.</summary>
    public class AskedTogetherTests
    {
        const string Designer = "this.idColumn.HeaderText = \"번호\";\nthis.quantityColumn.HeaderText = \"수량\";\nthis.amountColumn.HeaderText = \"금액\";\nthis.saveButton.Text = \"저장(&S)\";\nthis.closeButton.Text = \"닫기\";\nthis.Text = \"주문\";\n";
        const string Both = "- 수량과 금액은 오른쪽 맞춤\n- 표를 넓게";
        const string Right = "this.amountColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;\n";

        static string? Form(string request, string added, string code = "")
        {
            using var repo = new TempRepo();
            repo.Write("Main.Designer.cs", Designer + added);
            repo.Write("Main.cs", "class Main { }\n" + code);
            repo.Write("designer.txt", Designer);
            repo.Write("main.txt", "class Main { }\n");
            return AskedTogether.Missing(request, new[] { new ChangedFile(repo.Path_("Main.Designer.cs"), repo.Path_("designer.txt"), new[] { 1 }), new ChangedFile(repo.Path_("Main.cs"), repo.Path_("main.txt"), new[] { 1 }) }, repo.Context());
        }

        [Fact]
        public void The_one_that_was_left_is_named() => Assert.Equal(
            "The request names 수량, 금액 together (\"- 수량과 금액은 오른쪽 맞춤\"), and the change is only about amountColumn (금액): quantityColumn (수량) in Main.Designer.cs is as before. Do the same for quantityColumn.", Form(Both, Right));

        [Theory]
        [InlineData("저장 버튼과 닫기 버튼을 크게 해 주세요.", "this.saveButton.Width = 90;\n", "closeButton (닫기) in Main.Designer.cs is as before.")]
        [InlineData("Make '저장' and '닫기' larger", "this.saveButton.Width = 90;\n", "Do the same for closeButton.")]
        [InlineData("번호, 수량, 금액 열을 가운데로", "this.idColumn.Width = 20;\n", "quantityColumn (수량), amountColumn (금액) in Main.Designer.cs are as before. Do the same for quantityColumn and amountColumn.")]
        public void Buttons_and_lists_too(string request, string added, string expected) => Assert.Contains(expected, Form(request, added));

        [Theory]
        [InlineData(Both, Right + "this.quantityColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;\n", "")]
        [InlineData(Both, "", "")] // neither: something else is said about that
        [InlineData(Both, Right, "void F() { grid.Columns[1].DefaultCellStyle.Alignment = Right; }")] // by its number
        [InlineData(Both, Right, "void F() { foreach (DataGridViewColumn column in grid.Columns) column.Width = 3; }")]
        [InlineData(Both, Right, "void F() { quantityColumn.Width = 3; }")] // in the other file
        [InlineData("수량을 바꾸면 금액도 바뀌게", Right, "")] // not the same for both
        [InlineData("수량과 금액은 그대로 두고 표만 넓게", Right, "")]
        [InlineData("총수량과 금액을 보여 주세요", Right, "")] // another word
        public void What_was_done_or_is_not_asked_is_not(string request, string added, string code) => Assert.Null(Form(request, added, code));

        [Fact]
        public void A_column_can_be_given_by_its_number()
        {
            const string start = "amountColumn (금액): quantityColumn (수량) in Main.Designer.cs is as before.";
            Assert.Contains(start, Form(Both, "", "void F() { grid.Columns[2].Width = 3; }")!.Replace("only about ", ""));
            Assert.Contains(start, Form(Both, Right, "void F() { if (row.Cells[2].Value is null) return; }"));
            Assert.Null(Form(Both, Right, "void F(object s, DataGridViewCellFormattingEventArgs e) { if (e.ColumnIndex == 1) e.CellStyle.Alignment = Right; }"));
            Assert.Null(Form(Both, Right, "void F() { for (int i = 1; i < 3; i++) grid.Columns[i].Width = 3; }"));
        }

        const string Window = "<Window xmlns=\"p\" xmlns:x=\"x\">\n  <GridViewColumn Header=\"수량\" Width=\"60\" />\n  <GridViewColumn Header=\"금액\" Width=\"100\" />\n  <Button x:Name=\"SaveButton\" Content=\"저장\"\n    Width=\"80\" />\n  <Button x:Name=\"CloseButton\" Content=\"닫기\" />\n</Window>\n";

        static string? Xaml(string request, string from, string to)
        {
            using var repo = new TempRepo();
            repo.Write("Main.xaml", Window.Replace(from, to));
            repo.Write("before.txt", Window);
            return AskedTogether.Missing(request, new[] { new ChangedFile(repo.Path_("Main.xaml"), repo.Path_("before.txt"), new[] { 1 }) }, repo.Context());
        }

        [Fact]
        public void A_window_of_WPF_as_well()
        {
            Assert.Contains("only about SaveButton (저장): CloseButton (닫기) in Main.xaml is as before.", Xaml("버튼 두 개(저장, 닫기)의 너비를 같게", "Width=\"80\"", "Width=\"90\""));
            Assert.EndsWith("Do the same for <GridViewColumn ... \"수량\">.", Xaml(Both, "Width=\"100\"", "Width=\"120\""));
            Assert.Null(Xaml(Both, "Width=\"", "MinWidth=\""));
            Assert.Null(Xaml("버튼 두 개(저장, 닫기)의 너비를 같게", "\n    Width=\"80\"", " Width=\"80\"")); // only a line break
        }

        [Fact]
        public void A_new_window_is_left_alone()
        {
            using var repo = new TempRepo();
            repo.Write("Main.Designer.cs", Designer);
            Assert.Null(AskedTogether.Missing(Both, new[] { new ChangedFile(repo.Path_("Main.Designer.cs"), null, new[] { 1 }) }, repo.Context()));
        }
    }
}
