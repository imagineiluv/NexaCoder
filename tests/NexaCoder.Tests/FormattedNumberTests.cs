using System;
using System.Globalization;
using System.Linq;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"45,000" from the screen, and Convert.ToInt32.</summary>
    public class FormattedNumberTests
    {
        const string Designer = "partial class Main { void InitializeComponent() { this.grid.Columns.AddRange(new DataGridViewColumn[] { this.idColumn, this.amountColumn }); } }";

        static string[] In(string code, string filled = "grid.Rows.Add(o.Id, o.Total.ToString(\"N0\"));", string? before = null)
        {
            using var repo = new TempRepo();
            repo.Write("Main.cs", "partial class Main\n{\n    void Show(Order o)\n    {\n        " + filled + "\n        " + code + "\n    }\n}\n");
            repo.Write("Main.Designer.cs", Designer);
            if (before is not null) repo.Write("before.txt", before);
            var file = new ChangedFile(repo.Path_("Main.cs"), before is null ? null : repo.Path_("before.txt"), new[] { 1 });
            return FormattedNumber.Describe(new[] { file }, repo.Context().Display)?.Split('\n') ?? Array.Empty<string>();
        }

        [Fact]
        public void The_text_of_a_cell_is_named_with_what_reads_it() => Assert.Equal(
            "Main.cs, line 6: Convert.ToInt32(row.Cells[1].Value) throws a FormatException from 1,000 on: the cell holds the text of o.Total.ToString(\"N0\"), such as \"45,000\", and Convert.ToInt32 takes no comma. " +
            "Write Convert.ToDecimal(row.Cells[1].Value), which does.", Assert.Single(In("if (Convert.ToInt32(row.Cells[1].Value) >= 40000) Mark(row);")));

        [Theory]
        [InlineData("int n = int.Parse(row.Cells[\"amountColumn\"].Value.ToString());", "Write decimal.Parse(row.Cells[\"amountColumn\"].Value.ToString()), which does.")]
        [InlineData("int n = int.Parse(row.Cells[amountColumn.Index].Value?.ToString() ?? \"0\");", "Write decimal.Parse(")]
        [InlineData("long n = Int64.Parse((string)row.Cells[1].FormattedValue);", "Write decimal.Parse(")]
        [InlineData("var value = row.Cells[1].Value; if (value != null && Convert.ToInt32(value) > 3) Mark(row);", "Write Convert.ToDecimal(value), which does.")]
        [InlineData("if (int.TryParse(Convert.ToString(row.Cells[1].Value), out var n)) Mark(row);", "is false from 1,000 on: the cell holds")]
        [InlineData("if (int.TryParse(Convert.ToString(row.Cells[1].Value), out var n)) Mark(row);", "Write decimal.TryParse(Convert.ToString(row.Cells[1].Value), out var n), which does, with a decimal.")]
        public void It_is_found_through_what_is_around_it(string code, string expected) => Assert.Contains(expected, Assert.Single(In(code)));

        [Theory]
        [InlineData("sum.Text = $\"{total:N0}\";", true)]
        [InlineData("this.sum.Text = string.Format(\"{0:#,##0}\", total);", true)]
        [InlineData("sum.Text = total.ToString(\"0\");", false)]
        [InlineData("sum.Text = $\"{total:N0}원\";", false)] // nothing reads that as it is
        [InlineData("other.Text = total.ToString(\"N0\");", false)]
        public void A_label_too(string filled, bool found) => Assert.Equal(found, In("int n = int.Parse(sum.Text);", filled).Any(t => t.Contains("int.Parse(sum.Text) throws a FormatException from 1,000 on: sum.Text holds the text of")));

        [Theory]
        [InlineData("if (Convert.ToDecimal(row.Cells[1].Value) >= 40000) Mark(row);")]
        [InlineData("if (Convert.ToInt32(row.Cells[0].Value) >= 40000) Mark(row);")] // another cell
        [InlineData("if (Convert.ToInt32(row.Cells[i].Value) >= 40000) Mark(row);")]
        [InlineData("int n = int.Parse(row.Cells[1].Value.ToString(), NumberStyles.Number);")]
        [InlineData("int n = int.Parse(box.Text);")]
        public void What_reads_it_or_is_not_known_is_not(string code) => Assert.Empty(In(code));

        [Fact]
        public void Nor_what_was_so_before() => Assert.Empty(In("if (Convert.ToInt32(row.Cells[1].Value) >= 40000) Mark(row);", before: "x = Convert.ToInt32(row.Cells[1].Value);"));

        [Fact]
        public void So_it_is_in_NET()
        {
            var text = 45000.ToString("N0", CultureInfo.InvariantCulture);
            Assert.Throws<FormatException>(() => Convert.ToInt32((object)text, CultureInfo.InvariantCulture));
            Assert.False(int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
            Assert.Equal(45000m, Convert.ToDecimal((object)text, CultureInfo.InvariantCulture));
            Assert.True(decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out _));
        }
    }
}
