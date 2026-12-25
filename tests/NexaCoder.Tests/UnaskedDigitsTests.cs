using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>price.ToString("F2", CultureInfo.InvariantCulture) in a file for a program, and nobody spoke of two digits.</summary>
    public class UnaskedDigitsTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Request = "주문을 CSV로 내보내 주세요. 가격의 소수점은 Windows의 언어 설정과 관계없이 점입니다.";

        static string File(string body) => "using System;\nusing System.Globalization;\n\nnamespace Shop\n{\n    public class Line { public decimal Price { get; set; } public decimal? Discount { get; set; } public double Weight { get; set; } public decimal Share => Price / 3; }\n" +
            "    public class Export\n    {\n        public string Write(Line line, int count)\n        {\n            " + body + "\n        }\n    }\n}\n";

        static async Task<string?> In(string text, string request = Request, string before = "", string path = "src/Export.cs")
        {
            using var repo = new TempRepo();
            repo.Write("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write(path, text);
            return await Check.UnaskedDigitsAsync(repo.Root, repo.Context().Walker, request, repo.Path_(path), before, CancellationToken.None);
        }

        const string End = " The request does not ask for a number of digits. Write ";

        [Theory]
        [InlineData("return line.Price.ToString(\"F2\", CultureInfo.InvariantCulture);", "line 11 writes line.Price with \"F2\", so 1000 becomes 1000.00 and 1.2345 becomes 1.23." + End + "line.Price.ToString(CultureInfo.InvariantCulture), which keeps the value as it is.")]
        [InlineData("return line.Price.ToString(\"0.##\", CultureInfo.InvariantCulture);", "line 11 writes line.Price with \"0.##\", so 1.2345 becomes 1.23." + End + "line.Price.ToString(CultureInfo.InvariantCulture), which keeps the value as it is.")]
        [InlineData("var price = line.Price; return price.ToString(\"N0\", CultureInfo.InvariantCulture);", "line 11 writes price with \"N0\", so 1000 becomes 1,000 and 1.2345 becomes 1." + End + "price.ToString(CultureInfo.InvariantCulture), which keeps the value as it is.")]
        [InlineData("return FormattableString.Invariant($\"{line.Price:F2};{count}\");", "line 11 writes line.Price with \"F2\", so 1000 becomes 1000.00 and 1.2345 becomes 1.23." + End + "{line.Price}, which keeps the value as it is.")]
        public async Task It_is_named_with_what_becomes_of_a_value(string body, string told) => Assert.Equal(told, await In(File(body)));

        [Fact]
        public async Task A_value_that_was_written_as_it_is_before() => Assert.Contains("Write {line.Price} as before, which keeps the value as it is.",
            await In(File("return $\"{count};{line.Price:F2}\";"), before: File("return $\"{count};{line.Price}\";")));

        [Theory]
        [InlineData("return line.Price.ToString(CultureInfo.InvariantCulture);")]
        [InlineData("return line.Price.ToString(\"N0\");")] // for people
        [InlineData("return $\"{line.Price:N0}원\";")]
        [InlineData("return line.Weight.ToString(\"F2\", CultureInfo.InvariantCulture);")] // a double
        [InlineData("return line.Share.ToString(\"F2\", CultureInfo.InvariantCulture);")] // has no end
        [InlineData("var each = line.Price / count; return each.ToString(\"F2\", CultureInfo.InvariantCulture);")]
        [InlineData("return line.Price.ToString(\"G29\", CultureInfo.InvariantCulture);")]
        [InlineData("return DateTime.Now.ToString(\"yyyy\", CultureInfo.InvariantCulture);")]
        public async Task What_is_shown_or_calculated_is_not(string body) => Assert.Null(await In(File(body)));

        [Theory]
        [InlineData("가격은 소수점 아래 두 자리로 써 주세요.")]
        [InlineData("가격은 반올림해 주세요.")]
        [InlineData("가격은 12.50처럼 써 주세요.")]
        [InlineData("Write the price with two digits.")]
        public async Task Nor_what_was_asked_for(string request) => Assert.Null(await In(File("return line.Price.ToString(\"F2\", CultureInfo.InvariantCulture);"), request));

        [Fact]
        public async Task A_sorted_list_says_nothing_about_digits() => Assert.NotNull(await In(File("return line.Price.ToString(\"F2\", CultureInfo.InvariantCulture);"), "가격의 내림차순으로 내보내 주세요."));

        [Fact]
        public async Task Nor_how_the_file_does_it_already()
        {
            var text = File("return line.Price.ToString(\"F2\", CultureInfo.InvariantCulture);");
            Assert.Null(await In(text, before: text.Replace("line.Price.", "line.Discount.")));
            Assert.Null(await In(text, path: "tests/Shop.Tests/ExportTests.cs"));
        }
    }
}
