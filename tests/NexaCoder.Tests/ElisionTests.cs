using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Editing;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Placeholder comments and members left out are refused before anything is written.</summary>
    public class ElisionTests
    {
        const string Code = @"namespace Shop.Core
{
    class Order
    {
        int _total;

        public int Total() { return _total; }

        public void Add(int amount)
        {
            _total += amount;
            Log(amount);
        }

        public void Add(string amount) { Add(int.Parse(amount)); }

        void Log(int x) { }
    }
}
";

        static async Task<(TempRepo Repo, ToolContext Context)> OpenAsync(string name = "a.cs", string content = Code)
        {
            var repo = new TempRepo();
            repo.Write(name, content.Replace("\r\n", "\n"));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = name });
            return (repo, context);
        }

        [Theory]
        [InlineData("// ...")]
        [InlineData("    // ... existing code ...")]
        [InlineData("// rest of the code remains unchanged")]
        [InlineData("// Rest of the class")]
        [InlineData("// existing methods here")]
        [InlineData("/* ... */")]
        [InlineData("{ /* ... */ }")]
        [InlineData("# ... (unchanged)")]
        [InlineData("<!-- ... rest of the file ... -->")]
        [InlineData("// 기존 코드")]
        [InlineData("// 기존 코드 그대로 유지")]
        [InlineData("// ... 나머지 메서드 ...")]
        [InlineData("// 이하 동일")]
        [InlineData("// (…)")]
        [InlineData("// 중간 생략")]
        public void Placeholder_comments_are_recognized(string line) => Assert.True(ElisionGuard.IsElision(line), line);

        [Theory]
        [InlineData("// keep the total unchanged")]
        [InlineData("// The rest of the items are shipped later")]
        [InlineData("// existing orders keep their price")]
        [InlineData("// 기존 코드와 호환되도록 변환한다")]
        [InlineData("// 나머지는 다음 배송으로 넘긴다")]
        [InlineData("// Loading...")]
        [InlineData("// e.g. a, b, ...")]
        [InlineData("    Run(args); // ...")]
        [InlineData("var s = \"...\";")]
        [InlineData("//")]
        [InlineData("#region Other")]
        [InlineData("// Same total as the invoice")]
        public void Ordinary_comments_are_not(string line) => Assert.False(ElisionGuard.IsElision(line), line);

        [Fact]
        public async Task Write_edit_and_replace_symbol_refuse_a_placeholder()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var write = await new WriteTool().Run(context, new { path = "a.cs", content = "class Order\n{\n    // ... existing code ...\n}\n", delete_members = true });
                var symbol = await new ReplaceSymbolTool().Run(context, new { path = "a.cs", symbol = "Order.Log", new_code = "void Log(int x)\n{\n    // existing code\n}" });
                var edit = await new EditTool().Run(context, new { path = "a.cs", old_string = "Log(amount);", new_string = "// ..." });

                Assert.All(new[] { write, symbol, edit }, r => Assert.True(r.IsError));
                Assert.Contains("\"// ... existing code ...\"", write.Output);
                Assert.Contains("Nothing was written", write.Output);
                Assert.Equal(3, context.Stats[AgentStats.EditElided]);
                Assert.Equal(Code.Replace("\r\n", "\n"), repo.Read("a.cs"));
            }
        }

        [Fact]
        public async Task A_placeholder_that_was_there_before_and_prose_files_are_allowed()
        {
            var (repo, context) = await OpenAsync("b.cs", "class B\n{\n    // ...\n    int x;\n}\n");
            using (repo)
            {
                var kept = await new EditTool().Run(context, new { path = "b.cs", old_string = "int x;", new_string = "int y;" });
                Assert.False(kept.IsError, kept.Output);

                repo.Write("notes.md", "a\n");
                await new ReadTool().Run(context, new { path = "notes.md" });
                var prose = await new WriteTool().Run(context, new { path = "notes.md", content = "# ...\na\n" });
                Assert.False(prose.IsError, prose.Output);
            }
        }

        [Fact]
        public async Task Members_left_out_of_a_whole_file_are_named_until_confirmed()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var content = "namespace Shop.Core\n{\n    class Order\n    {\n        int _total;\n\n        public int Total() { return _total; }\n\n" +
                              "        public void Add(int amount) { _total += amount; }\n    }\n}\n";
                var refused = await new WriteTool().Run(context, new { path = "a.cs", content });
                Assert.True(refused.IsError);
                Assert.Contains("would disappear from a.cs: Order.Add(string amount), Order.Log(int x).", refused.Output);
                Assert.Contains("delete_members=true", refused.Output);
                Assert.Equal(1, context.Stats[AgentStats.EditWouldDelete]);

                var confirmed = await new WriteTool().Run(context, new { path = "a.cs", content, delete_members = true });
                Assert.False(confirmed.IsError, confirmed.Output);
                Assert.Equal(content, repo.Read("a.cs"));
            }
        }

        [Fact]
        public void Renames_moves_and_new_signatures_are_not_removals()
        {
            Assert.Empty(ElisionGuard.RemovedMembers(Code, Code.Replace("Total()", "Sum()")));
            Assert.Empty(ElisionGuard.RemovedMembers(Code, Code.Replace("class Order", "class Invoice")));
            Assert.Empty(ElisionGuard.RemovedMembers(Code, Code.Replace("Add(int amount)", "Add(decimal amount, int count)")));
            Assert.Empty(ElisionGuard.RemovedMembers(Code, Code.Replace("int _total;", "int _total { get; set; }")));
            Assert.Equal(new[] { "Order" }, ElisionGuard.RemovedMembers(Code, "namespace Shop.Core { }"));
        }

        [Fact]
        public async Task Replacing_a_type_without_its_members_is_refused_and_a_renamed_member_is_not()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var type = await new ReplaceSymbolTool().Run(context, new { path = "a.cs", symbol = "Order", new_code = "class Order\n{\n    int _total;\n    public int Total() { return _total + 1; }\n}" });
                Assert.True(type.IsError);
                Assert.Contains("Order.Add(int amount)", type.Output);

                var member = await new ReplaceSymbolTool().Run(context, new { path = "a.cs", symbol = "Order.Log", new_code = "void Trace(string text, int level) { System.Console.WriteLine(text); }" });
                Assert.False(member.IsError, member.Output);
            }
        }

        [Fact]
        public async Task A_file_that_gets_much_shorter_needs_confirmation()
        {
            var lines = Enumerable.Range(1, 40).Select(i => $"key{i}: {i}").ToList();
            var (repo, context) = await OpenAsync("c.yaml", string.Join("\n", lines) + "\n");
            using (repo)
            {
                var refused = await new WriteTool().Run(context, new { path = "c.yaml", content = string.Join("\n", lines.Take(25)) + "\n" });
                Assert.True(refused.IsError);
                Assert.Contains("from 40 to 25 non-empty lines", refused.Output);

                var smaller = await new WriteTool().Run(context, new { path = "c.yaml", content = string.Join("\n", lines.Take(35)) + "\n" });
                Assert.False(smaller.IsError, smaller.Output);
            }
        }
    }
}
