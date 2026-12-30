using System.Collections.Generic;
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
    /// <summary>Rows with another number of columns than their header, and quotes that have to be doubled.</summary>
    public class WrittenRowsTests
    {
        const string Header = "sb.AppendLine(\"Customer,Product,Price\");\n";

        static List<(string Stat, string Text)> In(string request, string code, string? before = null, string path = "src/OrderCsv.cs")
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            string file(string body) => "class OrderCsv\n{\n    string Write(Order o, StringBuilder sb, List<string> lines)\n    {\n" + body + "\n    }\n}\n";
            repo.Write(path, file(code));
            if (before is not null) repo.Write("before.cs", file(before));
            var changed = new ChangedFile(repo.Path_(path), before is null ? null : repo.Path_("before.cs"), new[] { 1 });
            return WrittenRows.Wrong(request, new[] { changed }, context.Display);
        }

        [Theory]
        [InlineData("sb.AppendLine($\"{o.Product},{price}\");", 2)]
        [InlineData("sb.AppendLine($\"\\\"{o.Product}\\\",{price}\");", 2)]
        [InlineData("sb.Append($\"{o.Customer},{o.Product},{price},{o.Count}\\r\\n\");", 4)]
        [InlineData("lines.Add(string.Join(\",\", o.Product, price));", 2)]
        [InlineData("sb.AppendLine(string.Join(\",\", new[] { o.Product, price }));", 2)]
        [InlineData("lines.AddRange(o.Lines.Select(l => $\"{l.Product},{l.Price}\"));", 2)]
        [InlineData("sb.AppendLine($\"{o.Customer},{o.Product},{price}\");", 0)]
        [InlineData("sb.AppendLine($\"{o.Customer.Replace(\",\", \" \")},{o.Product},{price}\");", 0)]
        [InlineData("sb.AppendLine(string.Join(\",\", o.Customer, o.Product, price));", 0)]
        [InlineData("sb.AppendLine(string.Join(\",\", values));", 0)] // not known how many
        [InlineData("sb.Append(o.Customer).Append(\",\"); sb.AppendLine($\"{o.Product},{price}\");", 0)] // written in parts
        [InlineData("sb.Append($\"{o.Customer},\"); sb.AppendLine($\"{o.Product},{price}\");\nsb.Append(\",\");", 0)]
        [InlineData("log.WriteLine($\"{o.Product}, {price}\");", 0)] // for people
        [InlineData("log.WriteLine($\"{o.Product};{price}\");", 0)]
        [InlineData("var key = $\"{o.Product},{price}\";", 0)] // not a line
        [InlineData("sb.AppendLine($\"{o.Product},{price}\"); sb.AppendLine(\"Name,City,Zip\");", 0)] // of which header
        public void Columns(string code, int count)
        {
            var found = In("Export the orders.", Header + code);
            if (count == 0) Assert.Empty(found);
            else Assert.StartsWith($"src/OrderCsv.cs: the header in line 5 has 3 columns (Customer,Product,Price), and the row in line 6 has {count} (", Assert.Single(found).Text);
        }

        [Fact]
        public void What_was_there_before_the_change_is_left_alone()
        {
            const string code = Header + "sb.AppendLine($\"{o.Product},{o.Price}\");";
            Assert.Empty(In("Export the orders.", code + "\nreturn 1;", before: code));
            Assert.Single(In("Export the orders.", code, before: "sb.AppendLine($\"{o.Product},{o.Price}\");"));
            Assert.Empty(In("Export the orders.", code, path: "tests/OrderCsvTests.cs"));
        }

        [Theory]
        [InlineData("값 안의 큰따옴표는 두 번 씁니다.", "return \"\\\"\" + v + \"\\\"\";", true)]
        [InlineData("A quote inside a value is doubled.", "if (v.Contains(\"\\\"\")) return $\"\\\"{v}\\\"\";", true)]
        [InlineData("값 안의 큰따옴표는 두 번 씁니다.", "return '\"' + v.Replace(\"\\\"\", \"\\\"\\\"\") + '\"';", false)]
        [InlineData("값 안의 큰따옴표는 두 번 씁니다.", "return @\"\"\"\" + v.Replace(@\"\"\"\", @\"\"\"\"\"\") + @\"\"\"\";", false)]
        [InlineData("값 안의 큰따옴표는 두 번 씁니다.", "foreach (var c in v) { if (c == '\"') sb.Append('\"'); sb.Append(c); }", false)]
        [InlineData("값 안의 큰따옴표는 두 번 씁니다.", "return \"\\\"\" + CsvText.Escape(v) + \"\\\"\";", false)] // other code does it
        [InlineData("값에 쉼표가 있으면 큰따옴표로 감쌉니다.", "return \"\\\"\" + v + \"\\\"\";", false)]
        public void Doubled_quotes(string request, string code, bool expected)
        {
            var found = In(request, code);
            Assert.Equal(expected, found.Count == 1 && found[0].Stat == AgentStats.ReviewQuotes);
            if (expected) Assert.EndsWith("no code does that: value.Replace(\"\\\"\", \"\\\"\\\"\").", found[0].Text);
        }

        const string Wrap = "값에 쉼표, 큰따옴표, 줄바꿈이 있으면 값을 큰따옴표로 감쌉니다.";

        [Theory]
        [InlineData("var value = o.Customer; if (value.Contains(',') || value.Contains('\"') || value.Contains('\\n')) value = '\"' + value + '\"'; sb.Append(value).Append(',').Append(o.Product);", "value")]
        [InlineData("sb.Append(o.Product.IndexOfAny(new[] { ',', '\"', '\\n' }) >= 0 ? '\"' + o.Product + '\"' : o.Product).Append(',').Append(o.Name);", "o.Product")]
        [InlineData("foreach (var field in fields) { if (field.Contains(\",\") || field.Contains(\"\\n\")) sb.Append('\"'); }", null)]
        [InlineData("for (int i = 0; i < 3; i++) if (values[i].Contains(\",\")) sb.Append('\"');", null)]
        [InlineData("string Quote(string value) => value.Contains(\",\") ? '\"' + value + '\"' : value; sb.Append(Quote(o.Customer));", null)]
        [InlineData("var all = fields.Select(f => f.Contains(\",\") ? '\"' + f + '\"' : f);", null)]
        [InlineData("if (a.Contains(\",\")) a = '\"' + a + '\"'; if (b.Contains(\",\")) b = '\"' + b + '\"';", null)] // each on its own
        public void One_value_is_looked_at_and_the_others_are_not(string code, string? on)
        {
            var found = In(Wrap, Header + code);
            if (on is null) Assert.Empty(found);
            else Assert.Equal($"src/OrderCsv.cs: line 6 looks for a comma or a quote in {on} only. Any other text of the row can have them too: move this into a method, static string Quote(string value), and call it for every text in the row.", Assert.Single(found).Text);
        }

        [Theory]
        [InlineData("var end = \"\\r\\n\"; foreach (var f in fields) if (f.Contains(',') || f.Contains(end)) sb.Append('\"');", Wrap, true)]
        [InlineData("foreach (var f in fields) if (f.Contains(\"\\r\\n\")) sb.Append('\"');", Wrap, true)]
        [InlineData("foreach (var f in fields) if (f.Contains(\"\\r\\n\") || f.Contains(\"\\n\")) sb.Append('\"');", Wrap, false)]
        [InlineData("foreach (var f in fields) if (f.IndexOfAny(new[] { '\\r', '\\n' }) >= 0) sb.Append('\"');", Wrap, false)]
        [InlineData("foreach (var f in fields) if (f.Contains(\"\\r\\n\")) sb.Append('\"');", "Values with a comma are quoted.", false)]
        public void A_line_break_can_be_one_character(string code, string request, bool told)
        {
            var found = In(request, Header + code);
            if (told) Assert.Equal(@"src/OrderCsv.cs: line 6 finds a line break in a value only when it is \r\n. It can be \n alone too: look for '\n' and '\r'.", Assert.Single(found).Text);
            else Assert.Empty(found);
        }

        [Fact]
        public async Task The_review_names_it()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            var context = repo.Context(config: config);
            var code = "class OrderCsv\n{\n    void Write(StringBuilder sb, Order o)\n    {\n        " + Header + "        sb.AppendLine($\"{o.Product},{o.Price}\");\n    }\n}\n";
            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/OrderCsv.cs", content = code }).ThenAnswer("Done.").ThenAnswer("The request wants it so.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), context, new SystemPromptBuilder(repo.Root, config, ""))
            {
                CheckCode = (request, files, token) => Task.FromResult(WrittenRows.Wrong(request, files, context.Display)),
            };

            await agent.RunAsync("Add a class that exports orders.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("has to be put right:\nsrc/OrderCsv.cs: the header in line 5 has 3 columns (Customer,Product,Price), and the row in line 6 has 2 ({o.Product},{o.Price}).", llm.Requests[2].Messages.Last().Content);
            Assert.Equal(1, context.Stats[AgentStats.ReviewColumns]);
        }
    }
}
