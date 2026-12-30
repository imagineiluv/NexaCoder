using System;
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
    /// <summary>A character that the request speaks of and no string has, and numbers with decimals that nobody asked for.</summary>
    public class AskedCharactersTests
    {
        const string Quotes = "주문을 CSV로 내보내는 클래스를 추가해 주세요. 값에 쉼표나 큰따옴표가 있으면 큰따옴표로 감쌉니다.";

        static T In<T>(string code, string? before, Func<ChangedFile[], Func<string, string>, T> check, string path = "src/OrderCsv.cs")
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            repo.Write(path, code);
            if (before is not null) repo.Write("before.cs", before);
            var file = new ChangedFile(System.IO.Path.Combine(repo.Root, path.Replace('/', '\\')), before is null ? null : System.IO.Path.Combine(repo.Root, "before.cs"), new[] { 1 });
            return check(new[] { file }, context.Display);
        }

        [Theory]
        [InlineData(Quotes, "sb.Append(\",\"); return \"\";", true)]
        [InlineData(Quotes, "// \"\\\"\"\n sb.Append(',');", true)] // only in a comment
        [InlineData(Quotes, "return \"\\\"\" + value + \"\\\"\";", false)]
        [InlineData(Quotes, "if (c == '\"') n++;", false)]
        [InlineData(Quotes, "return @\"\"\"\" + value;", false)]
        [InlineData(Quotes, "return $\"\" + @\"\" + \"\";", true)]
        [InlineData(Quotes, "sb.Append(CsvText.Quote(value));", false)] // other code does it
        [InlineData(Quotes, "sb.Append(Escape(value)); } static string Escape(string v) { return v;", true)]
        [InlineData("Export the orders: add a tab-separated writer.", "sb.Append(\",\");", true)]
        [InlineData("Export the orders: add a tab-separated writer.", "sb.Append('\\t');", false)]
        [InlineData("설정 화면에 탭을 하나 추가해 주세요.", "sb.Append(\",\");", false)] // a tab of the screen
        [InlineData("큰따옴표가 빠져서 컴파일이 안 됩니다. 고쳐 주세요.", "int a = 1;", false)]
        [InlineData("주문을 CSV로 내보내는 클래스를 추가해 주세요.", "sb.Append(\",\");", false)]
        public void Characters(string request, string code, bool found)
        {
            var text = In("class OrderCsv { string Write(string value) { " + code + " } }\n", null, (files, display) => AskedCharacters.Missing(request, files, display));
            Assert.Equal(found, text is not null);
            if (found) Assert.Contains("no string or character in src/OrderCsv.cs has a " + (request == Quotes ? "double quote (\"): " : "tab (\\t): "), text);
        }

        [Theory]
        [InlineData("주문을 CSV로 내보내 주세요. 소수점은 점입니다.", "p.ToString(\"F2\", CultureInfo.InvariantCulture)", null, "the format \"F2\" changes the number: 1000 is written as 1000.00")]
        [InlineData("Export the orders to a file.", "$\"{p:0.0}\"", null, "1000 is written as 1000.0,")]
        [InlineData("Export the orders to a file.", "p.ToString(\"N0\")", null, "1.25 is written as 1.")]
        [InlineData("주문을 CSV로 내보내 주세요. 가격은 소수점 둘째 자리까지.", "p.ToString(\"F2\")", null, null)]
        [InlineData("Export the prices as 12.50.", "p.ToString(\"F2\")", null, null)]
        [InlineData("합계를 보여 주는 클래스를 새 파일로 추가해 주세요.", "p.ToString(\"F2\")", null, null)] // for people
        [InlineData("주문을 CSV로 내보내 주세요.", "p.ToString(CultureInfo.InvariantCulture) + $\"{day:yyyy-MM-dd}\"", null, null)]
        [InlineData("주문을 CSV로 내보내 주세요.", "p.ToString(\"F2\")", "class OrderCsv { string Old(decimal p) => p.ToString(\"F2\"); }", null)] // as the file does already
        public void Decimals(string request, string code, string? before, string? expected)
        {
            var text = In("class OrderCsv { string Write(decimal p) => " + code + "; }\n", before, (files, display) => AskedCharacters.Rounding(request, files, display));
            if (expected is null) Assert.Null(text);
            else Assert.Contains(expected, text);
        }

        [Fact]
        public void Test_files_do_not_count() =>
            Assert.Null(In("class OrderCsvTests { string a = \",\"; }\n", null, (files, display) => AskedCharacters.Missing(Quotes, files, display), "tests/OrderCsvTests.cs"));

        [Fact]
        public async Task The_review_names_both()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            var context = repo.Context(config: config);
            const string code = "using System.Globalization;\nusing System.Text;\n\nclass OrderCsv\n{\n    public static string Write(string name, decimal price)\n    {\n        var sb = new StringBuilder();\n        sb.Append(name);\n" +
                                "        sb.Append(\",\");\n        sb.Append(price.ToString(\"F2\", CultureInfo.InvariantCulture));\n        return sb.ToString();\n    }\n}\n";
            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/OrderCsv.cs", content = code }).ThenAnswer("Done.").ThenAnswer("OK");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), context, new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync(Quotes, NullAgentObserver.Instance, CancellationToken.None);

            var review = llm.Requests[2].Messages.Last().Content;
            Assert.StartsWith("[review]", review);
            Assert.Contains("This was found in them and has to be put right:\nThe request speaks of \"큰따옴표\", and no string or character in src/OrderCsv.cs has a double quote", review);
            Assert.Contains("\nsrc/OrderCsv.cs: the format \"F2\" changes the number", review);
            Assert.EndsWith("Make the changes for it now with edit or replace_symbol, then build and test. Leave a point as it is only when the request itself wants it so, and say why.", review);
            Assert.DoesNotContain("reply with only: OK", review); // offered when nothing was found
            Assert.Equal((1, 1), (context.Stats[AgentStats.ReviewNoCharacter], context.Stats[AgentStats.ReviewRounding]));
        }

        [Theory]
        [InlineData("OK")]
        [InlineData("I have put both right.")]
        public async Task What_is_still_there_is_said_once_more(string answer)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            config.Llm.Model = "qwen3-8b";
            var context = repo.Context(config: config);
            const string code = "class OrderCsv\n{\n    string Price(decimal p) => p.ToString(\"F2\");\n}\n";
            const string edited = "class OrderCsv\n{\n    string Price(decimal p) => p.ToString(CultureInfo.InvariantCulture);\n}\n";
            const string request = "주문을 CSV로 내보내는 클래스를 추가해 주세요.";

            // It corrects it when it is told again.
            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/OrderCsv.cs", content = code }).ThenAnswer("Done.").ThenAnswer(answer)
                .ThenCall("write", new { path = "src/OrderCsv.cs", content = edited }).ThenAnswer("The price is written as it is now.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), context, new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.StartsWith("[note] This is not put right yet, the code still has it:\nsrc/OrderCsv.cs: the format \"F2\" changes the number", llm.Requests[3].Messages.Last().Content);
            Assert.True(llm.Requests[3].RequireTool);
            Assert.Equal(("The price is written as it is now.", 1), (result.FinalText, context.Stats[AgentStats.ReviewSaidAgain]));
            Assert.Equal(edited, repo.Read("src/OrderCsv.cs"));
        }

        [Fact]
        public async Task One_point_after_the_other_until_nothing_is_left()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            config.Llm.Model = "qwen3-8b";
            var context = repo.Context(config: config);
            static string Code(string price, string name) => "class OrderCsv\n{\n    string Price(decimal p) => p.ToString(" + price + ");\n    string Name(string n) => " + name + ";\n}\n";
            const string rounded = "\"F2\"", exact = "CultureInfo.InvariantCulture", plain = "n", quoted = "\"\\\"\" + n + \"\\\"\"";
            const string request = "주문을 CSV로 내보내는 클래스를 추가해 주세요. 쉼표가 들어 있는 값은 큰따옴표(\")로 감쌉니다.";

            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/OrderCsv.cs", content = Code(rounded, plain) }).ThenAnswer("Done.").ThenAnswer("OK")
                .ThenCall("write", new { path = "src/OrderCsv.cs", content = Code(exact, plain) }).ThenAnswer("Both are right now.")
                .ThenCall("write", new { path = "src/OrderCsv.cs", content = Code(exact, quoted) }).ThenAnswer("Now both are.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), context, new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            string first = llm.Requests[3].Messages.Last().Content!, second = llm.Requests[5].Messages.Last().Content!;
            Assert.StartsWith("[note] This is not put right yet, the code still has it:\n", first);
            Assert.Contains("F2", first);
            Assert.StartsWith("[note] This still has to be put right:\n", second);
            Assert.DoesNotContain("F2", second);
            Assert.True(llm.Requests[5].RequireTool);
            Assert.Equal(("Now both are.", 2), (result.FinalText, context.Stats[AgentStats.ReviewSaidAgain]));
        }

        [Fact]
        public async Task An_OK_after_more_changes_is_not_the_answer_for_the_user()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            static string Code(string access) => "class Orders\n{\n" + string.Concat(Enumerable.Range(1, 12).Select(n => $"    {access} int Count{n};\n")) + "}\n"; // long enough for a review
            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/Orders.cs", content = Code("internal") }).ThenAnswer("Orders counts the orders.")
                .ThenCall("write", new { path = "src/Orders.cs", content = Code("public") }).ThenAnswer("OK");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("주문 수를 세는 클래스를 추가해 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.StartsWith("[review]", llm.Requests[2].Messages.Last().Content);
            Assert.Equal((AgentStopReason.Completed, "Orders counts the orders."), (result.Reason, result.FinalText));
        }

        [Fact]
        public async Task An_edit_that_changes_nothing_hears_what_is_left()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            var context = repo.Context(config: config);
            const string line = "    string Price(decimal p) => p.ToString(\"F2\");", exact = "    string Price(decimal p) => p.ToString(CultureInfo.InvariantCulture);";
            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/OrderCsv.cs", content = "class OrderCsv\n{\n" + line + "\n}\n" }).ThenAnswer("Done.")
                .ThenCall("edit", new { path = "src/OrderCsv.cs", old_string = line, new_string = line })
                .ThenCall("edit", new { path = "src/OrderCsv.cs", old_string = line, new_string = exact })
                .ThenCall("edit", new { path = "src/OrderCsv.cs", old_string = exact, new_string = exact }).ThenAnswer("Now it is right.").ThenAnswer("Hello.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()).Add(new EditTool()), context, new SystemPromptBuilder(repo.Root, config, ""));
            await agent.RunAsync("주문을 CSV로 내보내는 클래스를 추가해 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            string first = llm.Requests[3].Messages.Last().Content!, later = llm.Requests[5].Messages.Last().Content!;
            Assert.Contains("Nothing was changed, and this still has to be put right:\nsrc/OrderCsv.cs: the format \"F2\" changes the number", first);
            Assert.DoesNotContain(CodingAgent.EditIsIn, first);
            Assert.Contains(CodingAgent.EditIsIn, later); // nothing is left then
            Assert.Equal(1, context.Stats[AgentStats.EditUnchangedStillFound]);

            // The next request starts without it.
            await agent.RunAsync("안녕", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Null(context.StillFound);
        }

        [Theory]
        [InlineData("qwen3-8b", 4, "Done.")] // nothing changed about it: then the answer from before stands
        [InlineData("big-model-400b", 3, "Done.")]
        public async Task Not_more_often_and_not_to_a_large_model(string model, int requests, string expected)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            config.Llm.Model = model;
            var llm = new ScriptedLlm().ThenCall("write", new { path = "src/OrderCsv.cs", content = "class OrderCsv\n{\n    string Price(decimal p) => p.ToString(\"F2\");\n}\n" })
                .ThenAnswer("Done.").ThenAnswer("OK").ThenAnswer("OK");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("주문을 CSV로 내보내는 클래스를 추가해 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal((requests, expected), (llm.Requests.Count, result.FinalText));
        }
    }
}
