using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A new file with a syntax error is not created, and the next call of the model is an edit of it, as if it was there.</summary>
    public class RefusedFileTests
    {
        const string Broken = "class Csv\n{\n    int A() => 1 +;\n    int B() => 2;\n}\n";

        static Task<ToolResult> Write(ToolContext context, string content) =>
            new WriteTool().ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = "Csv.cs", ["content"] = content }), context, CancellationToken.None);

        static Task<ToolResult> Edit(ToolContext context, string oldText, string newText) =>
            new EditTool().ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = "Csv.cs", ["old_string"] = oldText, ["new_string"] = newText }), context, CancellationToken.None);

        [Fact]
        public async Task An_edit_of_the_wrong_line_creates_it()
        {
            using var repo = new TempRepo();
            var context = repo.Context();

            var refused = await Write(context, Broken);
            Assert.True(refused.IsError);
            Assert.StartsWith("ERROR: Csv.cs was not created: the content has C# syntax errors.", refused.Output);
            Assert.EndsWith("The text is kept: correct only the wrong lines with edit, and the file is created as soon as it has no syntax errors.", refused.Output);
            Assert.False(File.Exists(repo.Path_("Csv.cs")));

            var made = await Edit(context, "int A() => 1 +;", "int A() => 1 + 1;");
            Assert.False(made.IsError, made.Output);
            Assert.StartsWith("Created Csv.cs (5 lines).", made.Output);
            Assert.Equal(Broken.Replace("1 +;", "1 + 1;"), repo.Read("Csv.cs").Replace("\r\n", "\n"));
            Assert.Equal(1, context.Stats[AgentStats.EditRefusedFile]);
            Assert.Null(context.Refused(repo.Path_("Csv.cs")));
        }

        [Fact]
        public async Task An_edit_that_leaves_an_error_is_kept_too()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            await Write(context, "class Csv\n{\n    int A() => 1 +;\n    int B() => 2 +;\n}\n");

            var first = await Edit(context, "1 +;", "1;");
            Assert.True(first.IsError);
            Assert.Contains("line 4", first.Output);
            Assert.DoesNotContain("line 3", first.Output);

            Assert.False((await Edit(context, "2 +;", "2;")).IsError);
            Assert.Contains("int A() => 1;", repo.Read("Csv.cs"));
        }

        [Fact]
        public async Task What_does_not_correct_it_says_why()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            await Write(context, Broken);

            var same = await Edit(context, "int A() => 1 +;", "int A() => 1 +;");
            Assert.True(same.IsError);
            Assert.StartsWith("ERROR: old_string and new_string are identical, so nothing was corrected. Csv.cs was not created", same.Output);

            var missing = await Edit(context, "int Z() => 0;", "int Z() => 1;");
            Assert.True(missing.IsError);
            Assert.StartsWith("ERROR: Csv.cs is not created yet. In the text that was kept for it: ", missing.Output);

            var symbol = await new ReplaceSymbolTool().ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = "Csv.cs", ["symbol"] = "Csv", ["new_code"] = "class Csv { }" }), context, CancellationToken.None);
            Assert.True(symbol.IsError);
            Assert.StartsWith("ERROR: replace_symbol cannot change a file that is not created yet. Csv.cs was not created", symbol.Output);

            var read = await new ReadTool().ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = "Csv.cs", ["offset"] = 3, ["limit"] = 1 }), context, CancellationToken.None);
            Assert.StartsWith("Csv.cs is not created yet: its text has syntax errors.", read.Output);
            Assert.EndsWith("\n    3|     int A() => 1 +;", read.Output);
        }

        [Fact]
        public async Task The_text_is_for_this_request_only_and_for_no_other_file()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            await Write(context, Broken);
            Assert.NotNull(context.Refused(repo.Path_("Csv.cs")));
            Assert.Null(context.Refused(repo.Path_("Other.cs")));

            context.Backups.CurrentTurn++;

            Assert.Null(context.Refused(repo.Path_("Csv.cs")));
            Assert.StartsWith("ERROR: Csv.cs does not exist. Use write to create it.", (await Edit(context, "1 +;", "1;")).Output);
        }

        [Fact]
        public async Task A_complete_write_still_works()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            await Write(context, Broken);
            Assert.False((await Write(context, "class Csv { }\n")).IsError);
            Assert.Null(context.Refused(repo.Path_("Csv.cs")));
            Assert.Equal(0, context.Stats[AgentStats.EditRefusedFile]);
        }
    }
}
