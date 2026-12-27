using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The new code as old_string and as new_string, where the file has another member of that name that does not compile.</summary>
    public class SentTwiceTests
    {
        const string Path = "Shop/Window.cs";
        const string Broken = "        void Delete(string id)\n        {\n            if (order == null) return;\n            _book.Remove(order);\n        }\n";
        const string Right = "        void Delete(string id)\n        {\n            if (_book.Remove(id)) Show();\n        }";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        static string Window(string delete) =>
            "using System.Collections.Generic;\n\nnamespace Shop\n{\n    public class Window\n    {\n        readonly HashSet<string> _book = new HashSet<string>();\n\n        void Show() { }\n\n" + delete + "    }\n}\n";

        /// <summary>A repository where an edit of this request left the method as it is given.</summary>
        static async Task<ToolContext> After(TempRepo repo, string delete)
        {
            const string start = "        void Delete(string id) { }\n";
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write(Path, Window(start));
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            await new ReadTool().Run(context, new { path = Path });
            Assert.False((await new EditTool(Check).Run(context, new { path = Path, old_string = start, new_string = delete })).IsError);
            return context;
        }

        static Task<ToolResult> Send(ToolContext context, string code) => new EditTool(Check).Run(context, new { path = Path, old_string = code, new_string = code });

        [Fact]
        public async Task The_member_that_does_not_compile_is_replaced()
        {
            using var repo = new TempRepo();
            var context = await After(repo, Broken);
            var result = await Send(context, Right);
            Assert.False(result.IsError, result.Output);
            Assert.EndsWith("\n[note] old_string and new_string were the same code, and Delete in the file was other code that did not compile. Delete was replaced with the code you sent.", result.Output);
            Assert.DoesNotContain("WARNING", result.Output);
            Assert.Equal(Window(Right + "\n"), repo.Read(Path));
            Assert.Equal(1, context.Stats[AgentStats.EditSentTwice]);

            // Once more: now it is in the file, and nothing is to be done.
            Assert.Contains("identical", (await Send(context, Right)).Output);
        }

        [Theory]
        [InlineData("            _book.Remove(order);")] // a line that is there: the code has to be another
        [InlineData("            if (_book.Remove(id)) Show();")] // no whole member
        [InlineData("        void Delete(int id)\n        {\n            Show();\n        }")] // another overload
        [InlineData("        void Drop(string id)\n        {\n            Show();\n        }")] // none of that name
        [InlineData("        void Show()\n        {\n            _book.Clear();\n        }")] // the one in the file compiles
        [InlineData("        void Delete(string id)\n        {\n            Show();\n        }\n\n        void Other() { }")]
        public async Task Otherwise_nothing_is_changed(string code)
        {
            using var repo = new TempRepo();
            var context = await After(repo, Broken);
            var result = await Send(context, code);
            Assert.True(result.IsError);
            Assert.StartsWith("ERROR: old_string and new_string are identical. Nothing was changed", result.Output);
            Assert.Equal(Window(Broken), repo.Read(Path));
        }

        [Fact]
        public async Task A_file_that_compiles_stays()
        {
            using var repo = new TempRepo();
            var context = await After(repo, "        void Delete(string id) => _book.Remove(id);\n");
            Assert.True((await Send(context, Right)).IsError);
            Assert.DoesNotContain("Show();", repo.Read(Path));
        }
    }
}
