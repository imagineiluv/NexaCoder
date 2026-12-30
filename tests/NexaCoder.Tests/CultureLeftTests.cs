using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A type that a request makes independent of the language of the PC: what is left of it.</summary>
    public class CultureLeftTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Read = "var price = decimal.Parse(text);", ReadRight = "var price = decimal.Parse(text, CultureInfo.InvariantCulture);";

        static string File(string read, string rest) =>
            "using System;\nusing System.Globalization;\nusing System.IO;\n\nnamespace Shop\n{\n    class Prices\n    {\n        void Read(string text)\n        {\n            " + read + "\n        }\n\n" +
            "        void Write(TextWriter to, decimal price, double? rate, DateTime day, int count, string name)\n        {\n            " + rest + "\n        }\n    }\n}\n";

        static async Task<(string Output, ToolContext Context)> Edit(string rest)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Prices.cs", File(Read, rest));
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            await new ReadTool().Run(context, new { path = "Shop/Prices.cs" });
            return ((await new EditTool(Check).Run(context, new { path = "Shop/Prices.cs", old_string = Read, new_string = ReadRight })).Output, context);
        }

        [Theory]
        [InlineData("to.WriteLine($\"{name};{price:F2};{count}\");", "{price:F2} writes a decimal in that language. Write FormattableString.Invariant($\"...\") around the text.")]
        [InlineData("to.WriteLine($\"{name};{rate}\");", "{rate} writes a double in that language.")]
        [InlineData("to.WriteLine($\"{day:yyyy/MM/dd}\");", "{day:yyyy/MM/dd} writes a DateTime in that language.")]
        [InlineData("to.WriteLine(price.ToString(\"F2\"));", "price.ToString(\"F2\") writes a decimal in that language. Pass CultureInfo.InvariantCulture as the last argument.")]
        [InlineData("to.WriteLine(day.ToString());", "day.ToString() writes a DateTime in that language.")]
        [InlineData("to.WriteLine(name + \";\" + price);", "price is a decimal that is written in that language. Write price.ToString(CultureInfo.InvariantCulture).")]
        [InlineData("day = DateTime.Parse(name);", "DateTime.Parse(name) reads in that language. Pass CultureInfo.InvariantCulture as the last argument.")]
        [InlineData("if (decimal.TryParse(name, out var p)) to.WriteLine(count);", "Pass CultureInfo.InvariantCulture, with NumberStyles.Number before the out argument.")]
        [InlineData("price = Convert.ToDecimal(name);", "Convert.ToDecimal(name) reads in that language.")]
        public async Task The_lines_that_are_left_are_named(string rest, string advice)
        {
            var (output, context) = await Edit(rest);
            Assert.Contains("WARNING: Prices uses CultureInfo.InvariantCulture now, but these lines still depend on the language of the PC. Change them too, unless their text is only shown to people:\n  line 16: ", output);
            Assert.Contains(advice, output);
            Assert.Equal(1, context.Stats[AgentStats.EditCultureLeft]);
        }

        [Theory]
        [InlineData("to.WriteLine(FormattableString.Invariant($\"{name};{price:F2};{day:yyyy/MM/dd}\"));")]
        [InlineData("to.WriteLine(price.ToString(\"F2\", CultureInfo.InvariantCulture) + day.ToString(\"yyyyMMdd\"));")]
        [InlineData("to.WriteLine($\"{name};{count};{day:yyyy-MM-dd}\");")]
        [InlineData("throw new ArgumentException($\"{price} is too much for \" + name);")]
        [InlineData("count = int.Parse(name);")]
        [InlineData("day = DateTime.Parse(name, CultureInfo.InvariantCulture);")]
        public async Task What_does_not_depend_on_it_is_not(string rest) => Assert.DoesNotContain("language of the PC", (await Edit(rest)).Output);

        [Fact]
        public async Task A_request_that_is_not_about_it_hears_nothing()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Prices.cs", File(ReadRight, "to.WriteLine($\"{price}\");"));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Shop/Prices.cs" });
            var output = (await new EditTool(Check).Run(context, new { path = "Shop/Prices.cs", old_string = "$\"{price}\"", new_string = "$\"{name};{price}\"" })).Output;
            Assert.DoesNotContain("language of the PC", output);
        }

        [Fact]
        public async Task A_later_edit_is_told_too_until_all_is_done()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Prices.cs", File(Read, "to.WriteLine($\"{price}\");"));
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            await new ReadTool().Run(context, new { path = "Shop/Prices.cs" });
            async Task<string> Replace(string old, string now) => (await new EditTool(Check).Run(context, new { path = "Shop/Prices.cs", old_string = old, new_string = now })).Output;
            Assert.Contains("{price} writes a decimal", await Replace(Read, ReadRight));
            Assert.Contains("{price:F2} writes a decimal", await Replace("$\"{price}\"", "$\"{price:F2}\""));
            Assert.DoesNotContain("WARNING", await Replace("$\"{price:F2}\"", "FormattableString.Invariant($\"{price:F2}\")"));
        }
    }
}
