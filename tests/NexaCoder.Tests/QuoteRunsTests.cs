using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"""  where "\"" was meant: one level of \ was lost on the way through JSON.</summary>
    public class QuoteRunsTests
    {
        static string File(string line) => "using System.Text;\n\nclass Csv\n{\n    string Write(string value, StringBuilder text)\n    {\n        " + line + "\n        return value;\n    }\n}\n";

        [Theory]
        [InlineData("if (value.Contains(\"\"\")) text.Append('x');", "if (value.Contains(\"\\\"\")) text.Append('x');")]
        [InlineData("text.Append(\"\"\"\"); // Double the quote", "text.Append(\"\\\"\\\"\"); // Double the quote")]
        [InlineData("value = value.Replace(\"\"\", \"\"\"\");", "value = value.Replace(\"\\\"\", \"\\\"\\\"\");")]
        [InlineData("value = \"\"\" + value + \"\"\";", "value = \"\\\"\" + value + \"\\\"\";")]
        [InlineData("text.Append(value[0] == '\"' ? \"\"\" : value);", "text.Append(value[0] == '\"' ? \"\\\"\" : value);")]
        [InlineData("value = $\"\"\"{value}\"\"\"\";", "value = $\"\\\"{value}\\\"\";")]
        public void What_was_meant_is_told_from_what_stands_around_it(string sent, string meant) => Assert.Equal(File(meant), QuoteRuns.Repair(File(sent), null, LanguageVersion.CSharp9)?.Text);

        [Fact]
        public void The_model_is_told() => Assert.Equal("\"\"\" at line 7 was written as \"\\\"\": a quote in a C# string is \\\"", QuoteRuns.Repair(File("if (value.Contains(\"\"\")) return value;"), null)?.What);

        [Theory]
        [InlineData("value = @\"\"\"a\"\"\";")] // right in a verbatim string
        [InlineData("value = \"a\\\"\" + \"\\\"\\\"\";")]
        [InlineData("value = \"\"\"raw \"text\" here\"\"\";")] // right in C# 11
        [InlineData("value = \"\"\"never closed;")]
        public void Right_code_and_code_that_it_does_not_help_stay_as_they_are(string line) => Assert.Null(QuoteRuns.Repair(File(line), null));

        [Fact]
        public void An_interpolated_raw_string_is_a_mistake_only_before_CSharp_11()
        {
            var text = File("value = $\"\"\"{value}\"\"\";");
            Assert.Equal(File("value = $\"\\\"{value}\\\"\";"), QuoteRuns.Repair(text, null, LanguageVersion.CSharp9)?.Text);
            Assert.Null(QuoteRuns.Repair(text, null, LanguageVersion.CSharp11));
        }

        [Fact]
        public async Task A_new_file_is_written_as_meant_and_can_be_edited_with_the_same_quotes()
        {
            using var repo = new TempRepo();
            repo.Write("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            var context = repo.Context(config: new NexaConfig());
            var check = new SemanticEditCheck(new SemanticWorkspace());

            var made = await new WriteTool(check).ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = "Csv.cs", ["content"] = File("value = $\"\"\"{value}\"\"\";") }), context, CancellationToken.None);

            Assert.False(made.IsError, made.Output);
            Assert.Contains("NexaCoder also put the quotes right: $\"\"\"{value}\"\"\" at line 7 was written as $\"\\\"{value}\\\"\"", made.Output);
            Assert.Contains("value = $\"\\\"{value}\\\"\";", repo.Read("Csv.cs"));

            var edited = await new EditTool(check).ExecuteAsync(new ToolArgs(new JsonObject
            {
                ["path"] = "Csv.cs", ["old_string"] = "        value = $\"\"\"{value}\"\"\";", ["new_string"] = "        value = $\"\"\"{value.Trim()}\"\"\";",
            }), context, CancellationToken.None);
            Assert.False(edited.IsError, edited.Output);
            Assert.Contains("value = $\"\\\"{value.Trim()}\\\"\";", repo.Read("Csv.cs"));
            Assert.Equal(1, context.Stats[AgentStats.EditQuotes]);
        }
    }
}
