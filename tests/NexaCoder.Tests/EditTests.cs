using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools.Editing;
using Xunit;

namespace NexaCoder.Tests
{
    public class SearchAndEditOptionTests
    {
        [Fact]
        public async Task Grep_shows_lines_around_a_match_or_only_the_files()
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "l1\nl2\n  hit\nl4\nhit\nl6\nl7\nl8\nl9\nhit\n");
            repo.Write("b.cs", "hit\n");
            var context = repo.Context();
            Assert.Equal(
                "a.cs-2- l2\na.cs:3:   hit\na.cs-4- l4\na.cs:5: hit\na.cs-6- l6\n--\na.cs-9- l9\na.cs:10: hit\n--\nb.cs:1: hit",
                (await new GrepTool().Run(context, new { pattern = "hit", context = 1 })).Output);
            Assert.Equal("a.cs (3)\nb.cs (1)", (await new GrepTool().Run(context, new { pattern = "hit", files_only = true, context = 2 })).Output);
        }

        [Fact]
        public async Task Near_line_picks_one_of_several_places()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\na\na\na\nx\nb\n");
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "a.txt" });
            var unclear = await new EditTool().Run(context, new { path = "a.txt", old_string = "x", new_string = "y" });
            Assert.Contains("(lines 1, 5). Set near_line", unclear.Output);

            // Line 3 is as far from 1 as from 5.
            Assert.True((await new EditTool().Run(context, new { path = "a.txt", old_string = "x", new_string = "y", near_line = 3 })).IsError);
            var done = await new EditTool().Run(context, new { path = "a.txt", old_string = "x", new_string = "y", near_line = 4 });
            Assert.Contains("the occurrence at line 5", done.Output);
            Assert.Equal("x\na\na\na\ny\nb\n", repo.Read("a.txt"));
        }
    }

    public class EditMatcherTests
    {
        const string Code = @"class A
{
    void M()
    {
        int x = 1;
        Log(x);
    }

    void N()
    {
        Log(2);
    }
}
";

        [Fact]
        public void Exact_unique_match()
        {
            var m = EditMatcher.Find(Code, "int x = 1;", "int x = 2;", false);
            Assert.Null(m.Error);
            Assert.Equal("exact", m.Strategy);
            Assert.Contains("int x = 2;", EditMatcher.Apply(Code, m));
        }

        [Fact]
        public void Multiple_matches_require_more_context_or_replace_all()
        {
            var m = EditMatcher.Find(Code, "Log(", "Trace(", false);
            Assert.NotNull(m.Error);
            Assert.Contains("2 places (lines 6, 11)", m.Error);

            var all = EditMatcher.Find(Code, "Log(", "Trace(", true);
            Assert.Null(all.Error);
            Assert.DoesNotContain("Log(", EditMatcher.Apply(Code, all));
        }

        [Fact]
        public void Strips_line_numbers_copied_from_read_output()
        {
            var m = EditMatcher.Find(Code, "    5|         int x = 1;\n    6|         Log(x);", "        int y = 1;\n        Log(y);", false);
            Assert.Null(m.Error);
            Assert.StartsWith("line-numbers-removed", m.Strategy);
            Assert.Contains("        int y = 1;\n        Log(y);", EditMatcher.Apply(Code, m));
        }

        [Fact]
        public void Ignores_indentation_differences_and_reindents_replacement()
        {
            // The model dropped the file's indentation.
            var m = EditMatcher.Find(Code, "void N()\n{\n    Log(2);\n}", "void N()\n{\n    Log(3);\n}", false);
            Assert.Null(m.Error);
            Assert.Equal("trimmed lines", m.Strategy);
            var result = EditMatcher.Apply(Code, m);
            Assert.Contains("    void N()\n    {\n        Log(3);\n    }", result);
        }

        const string Columns = "        void Init()\n        {\n            this.grid.Columns.AddRange(new Column[] {\n            this.idColumn,\n            this.amountColumn});\n            this.grid.Name = \"grid\";\n        }\n";

        /// <summary>A model writes the end of the list on a line of its own; the designer does not.</summary>
        [Theory]
        [InlineData("this.grid.Columns.AddRange(new Column[] {\n    this.idColumn,\n    this.amountColumn\n});\nthis.grid.Name = \"grid\";", "this.grid.Columns.AddRange(new Column[] {\n    this.idColumn,\n    this.amountColumn\n});\nthis.grid.Fill = true;\nthis.grid.Name = \"grid\";",
            "            this.amountColumn});\n            this.grid.Fill = true;\n            this.grid.Name = \"grid\";\n        }\n")] // what it only copied stays as it was
        [InlineData("this.grid.Columns.AddRange(new Column[] { this.idColumn, this.amountColumn });\nthis.grid.Name = \"grid\";", "this.grid.Columns.AddRange(new Column[] { this.idColumn, this.amountColumn });\nthis.grid.Name = \"orders\";",
            "            this.amountColumn});\n            this.grid.Name = \"orders\";\n        }\n")]
        [InlineData("this.idColumn,\nthis.amountColumn\n});", "this.idColumn,\nthis.dateColumn,\nthis.amountColumn\n});",
            "            this.idColumn,\n            this.dateColumn,\n            this.amountColumn});\n            this.grid.Name = \"grid\";\n        }\n")]
        public void Finds_the_text_with_other_line_breaks(string oldText, string newText, string end)
        {
            var m = EditMatcher.Find(Columns, oldText, newText, false);
            Assert.Null(m.Error);
            Assert.Equal("other line breaks", m.Strategy);
            var result = EditMatcher.Apply(Columns, m);
            Assert.EndsWith(end, result);
            Assert.StartsWith("        void Init()\n        {\n            this.grid.Columns.AddRange(new Column[] {\n            this.idColumn,\n", result);
        }

        [Theory]
        [InlineData("this.amountColumn\n});\nthis.grid", "this.amountColumn\n});\nthis.list")] // ends in the middle of a line
        [InlineData("this.idColumn,\nthis.amountColumn,\n});", "this.idColumn\n});")] // a comma more is another text
        [InlineData("this.grid.Columns.AddRange(new Column[] {\nthis.idColumn, this.amountColumn\n});", "this.grid.Columns.AddRange(new Column[] {\nthis.idColumn\n});")] // the change is within a line of the file: which part of it stays cannot be told
        public void Otherwise_it_is_not_found(string oldText, string newText) => Assert.NotNull(EditMatcher.Find(Columns, oldText, newText, false).Error);

        [Fact]
        public void Nor_when_there_are_two_places() =>
            Assert.NotNull(EditMatcher.Find(Columns + Columns, "this.idColumn,\nthis.amountColumn\n});", "this.amountColumn\n});", false).Error);

        [Fact]
        public void Collapses_inner_whitespace_differences()
        {
            var m = EditMatcher.Find(Code, "int  x =  1;", "int x = 5;", false);
            Assert.Null(m.Error);
            Assert.Contains("        int x = 5;", EditMatcher.Apply(Code, m));
        }

        [Fact]
        public void Decodes_over_escaped_text()
        {
            var m = EditMatcher.Find(Code, "int x = 1;\\n        Log(x);", "int x = 1;\\n        Log(x + 1);", false);
            Assert.Null(m.Error);
            Assert.Contains("Log(x + 1);", EditMatcher.Apply(Code, m));
        }

        [Fact]
        public void Not_found_shows_the_most_similar_lines()
        {
            var m = EditMatcher.Find(Code, "int x = 100;", "int x = 2;", false);
            Assert.NotNull(m.Error);
            Assert.Contains("most similar text starts at line 5", m.Error);
            Assert.Contains("    5|         int x = 1;", m.Error);
        }

        [Fact]
        public void Deleting_lines_with_a_fuzzy_match_removes_the_line_breaks()
        {
            var m = EditMatcher.Find(Code, "\tLog(x);", "", false);
            Assert.Null(m.Error);
            Assert.True(m.LineBased);
            var result = EditMatcher.Apply(Code, m);
            Assert.Contains("int x = 1;\n    }", result);
        }
    }

    public class FileToolTests
    {
        [Fact]
        public async Task Read_shows_numbered_lines_and_paging_hint()
        {
            using var repo = new TempRepo();
            repo.Write("big.txt", string.Join("\n", Enumerable.Range(1, 500).Select(i => $"row {i}")) + "\n");
            var ctx = repo.Context();

            var result = await new ReadTool().Run(ctx, new { path = "big.txt", offset = 10, limit = 3 });

            Assert.False(result.IsError);
            Assert.Contains("big.txt (lines 10-12 of 500)", result.Output);
            Assert.Contains("   11| row 11", result.Output);
            Assert.Contains("offset=13", result.Output);
        }

        [Fact]
        public async Task The_first_read_of_a_short_file_shows_all_of_it()
        {
            using var repo = new TempRepo();
            string Rows(int count, int width = 0) => string.Join("\n", Enumerable.Range(1, count).Select(i => $"row {i}" + new string('x', width))) + "\n";
            repo.Write("short.txt", Rows(120));
            repo.Write("long.txt", Rows(201));
            repo.Write("wide.txt", Rows(120, 200));
            var ctx = repo.Context();

            var first = (await new ReadTool().Run(ctx, new { path = "short.txt", offset = 40, limit = 20 })).Output;
            Assert.StartsWith("short.txt (lines 1-120 of 120) [a short file: this is all of it]\n    1| row 1\n", first);
            Assert.EndsWith("  120| row 120", first);

            // From then on what is asked for, so that a look at a changed place stays small.
            Assert.StartsWith("short.txt (lines 40-59 of 120)\n   40| row 40\n", (await new ReadTool().Run(ctx, new { path = "short.txt", offset = 40, limit = 20 })).Output);
            Assert.StartsWith("long.txt (lines 40-59 of 201)\n", (await new ReadTool().Run(ctx, new { path = "long.txt", offset = 40, limit = 20 })).Output);
            Assert.StartsWith("wide.txt (lines 40-59 of 120)\n", (await new ReadTool().Run(ctx, new { path = "wide.txt", offset = 40, limit = 20 })).Output);

            // Whole again once a summary has taken its text out of the conversation.
            ctx.Tracker.KeepShown(path => !path.EndsWith("short.txt", System.StringComparison.Ordinal));
            Assert.True(ctx.Tracker.HasRead(ctx.ResolvePath("short.txt")));
            Assert.Equal(first, (await new ReadTool().Run(ctx, new { path = "short.txt", offset = 40, limit = 20 })).Output);

            // In a small context window one read does not take all the room.
            ctx.Config.Llm.ContextWindow = 8000;
            var part = (await new ReadTool().Run(ctx, new { path = "wide.txt" })).Output;
            Assert.Contains("wide.txt (lines 1-37 of 120)\n", part);
            Assert.Contains("Continue with offset=38", part);
        }

        [Fact]
        public async Task Read_suggests_the_right_path_and_lists_directories()
        {
            using var repo = new TempRepo();
            repo.Write("src/deep/Program.cs", "class P {}");
            var ctx = repo.Context();

            var missing = await new ReadTool().Run(ctx, new { path = "Program.cs" });
            Assert.True(missing.IsError);
            Assert.Contains("Did you mean: src/deep/Program.cs", missing.Output);

            var listing = await new ReadTool().Run(ctx, new { path = "src" });
            Assert.Contains("deep/", listing.Output);
        }

        [Theory]
        // The same bracket is missing in both texts.
        [InlineData("Equal(11, stock.Of(\"Pen\");", "Equal(10, stock.Of(\"Pen\");", "        Equal(10, stock.Of(\"Pen\"));")]
        // The bracket is missing in old_string only.
        [InlineData("Equal(11, stock.Of(\"Pen\");", "Equal(10, stock.Of(\"Pen\"));", "        Equal(10, stock.Of(\"Pen\"));")]
        // It is missing right where the change is.
        [InlineData("Equal(11, stock.Of(\"Pen\");", "Equal(11, stock.Of(\"Pen\", 2);", "        Equal(11, stock.Of(\"Pen\", 2));")]
        // Brackets that mean something stay as they are in the file.
        [InlineData("int price = one * count + fee;", "int price = one * count + tax;", "        int price = one * (count + tax);")]
        // More than brackets differ, or the text fits two places.
        [InlineData("Equal(12, stock.Of(\"Pen\");", "Equal(10, stock.Of(\"Pen\");", null)]
        [InlineData("Twice(stock.Of(\"Ink\");", "Once(stock.Of(\"Ink\");", null)]
        // The result would not be C#.
        [InlineData("Equal(11, stock.Of(\"Pen\");", "Equal(10 stock.Of(\"Pen\");", null)]
        public async Task An_edit_that_only_lacks_a_bracket_is_made(string oldText, string newText, string? line)
        {
            using var repo = new TempRepo();
            const string code = "class T\n{\n    void M(int one, int count, int fee, int tax)\n    {\n        Equal(11, stock.Of(\"Pen\"));\n        int price = one * (count + fee);\n        Twice(stock.Of(\"Ink\"));\n        Twice(stock.Of(\"Ink\"));\n    }\n}\n";
            repo.Write("T.cs", code);
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "T.cs" });

            var result = await new EditTool().Run(ctx, new { path = "T.cs", old_string = oldText, new_string = newText });

            Assert.Equal(line is null, result.IsError);
            Assert.Equal(line is null ? 0 : 1, ctx.Stats["edit.match.brackets"]);
            if (line is null)
            {
                Assert.Equal(code, repo.Read("T.cs"));
                return;
            }

            Assert.Contains(line + "\n", repo.Read("T.cs"));
            Assert.Equal(code.Split('\n').Length, repo.Read("T.cs").Split('\n').Length);
            Assert.Contains("the brackets of the file were kept", result.Output);
        }

        [Fact]
        public async Task A_broken_rewrite_of_a_file_is_told_how_to_add_to_it()
        {
            using var repo = new TempRepo();
            const string file = "namespace N\n{\n    class T\n    {\n        void A()\n        {\n        }\n    }\n}\n";
            repo.Write("T.cs", file.Replace("\n", "\r\n"));
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "T.cs" });

            var broken = await new WriteTool().Run(ctx, new { path = "T.cs", content = file.Replace("    }\n}\n", "        void B()\n        {\n    }\n}\n") });
            Assert.True(broken.IsError);
            Assert.EndsWith("Call edit with this old_string, the end of the file:\n    }\n}\nand this new_string:\n<the new member>\n    }\n}", broken.Output);

            // What it says works.
            var edit = await new EditTool().Run(ctx, new { path = "T.cs", old_string = "    }\n}", new_string = "\n        void B()\n        {\n        }\n    }\n}" });
            Assert.False(edit.IsError, edit.Output);
            Assert.EndsWith("        void B()\r\n        {\r\n        }\r\n    }\r\n}\r\n", repo.Read("T.cs"));
        }

        [Theory]
        [InlineData("class A\n{\n    int x;\n}\n", "", "}\n")]
        [InlineData("class A\n{\n    void M()\n    {\n    }\n}\n", "    }\n", "}\n")] // "}" is there twice
        [InlineData("namespace N\n{\n    class A\n    {\n    }\n\n    class B\n    {\n        class C\n        {\n        }\n    }\n}", "", "    }\n}")]
        [InlineData("class A { }\n", null, null)] // one line
        [InlineData("class A\n{\n}\n// end\n", null, null)]
        [InlineData("enum E { A }\n", null, null)]
        public void The_end_of_the_last_type_is_found(string text, string? before, string? end)
        {
            var last = CSharpStructure.EndOfLastType(text);
            Assert.Equal(end, last?.End);
            Assert.Equal(before, last?.Before);
        }

        [Fact]
        public async Task An_edit_that_is_made_already_is_said_to_be_done()
        {
            using var repo = new TempRepo();
            repo.Write("Price.cs", "class Price\n{\n    string Text(decimal d) => d.ToString();\n    string Other() => null;\n}\n");
            var ctx = repo.Context();
            ctx.Backups.CurrentTurn = 1;
            await new ReadTool().Run(ctx, new { path = "Price.cs" });
            const string old = "    string Text(decimal d) => d.ToString();", now = "    string Text(decimal d) => d.ToString(\"N0\");";
            Assert.False((await new EditTool().Run(ctx, new { path = "Price.cs", old_string = old, new_string = now })).IsError);

            foreach (var again in new[]
                     {
                         await new EditTool().Run(ctx, new { path = "Price.cs", old_string = now, new_string = now }),
                         await new ReplaceSymbolTool().Run(ctx, new { path = "Price.cs", symbol = "Text", new_code = now }),
                     })
            {
                Assert.True(again.IsError);
                Assert.Contains(CodingAgent.EditIsIn + ": do not send it again. Make the edits that are still missing in other places; when there are none, call build.", again.Output);
            }

            // What was there before is not the model's edit, and in the next request neither is.
            const string other = "    string Other() => null;";
            Assert.Contains("Nothing was built since you changed Price.cs", (await new EditTool().Run(ctx, new { path = "Price.cs", old_string = other, new_string = other })).Output);
            ctx.Backups.CurrentTurn = 2;
            Assert.Contains("Nothing was built since you changed Price.cs", (await new EditTool().Run(ctx, new { path = "Price.cs", old_string = now, new_string = now })).Output);
        }

        [Fact]
        public async Task A_change_that_changes_nothing_says_that_the_cause_is_elsewhere()
        {
            using var repo = new TempRepo();
            repo.Write("src/Stock.cs", "class Stock\n{\n    int Free(string id) => OnHand(id) - Reserved(id);\n}\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "src/Stock.cs" });
            const string code = "    int Free(string id) => OnHand(id) - Reserved(id);";

            var same = await new EditTool().Run(ctx, new { path = "src/Stock.cs", old_string = code, new_string = code });
            Assert.True(same.IsError);
            Assert.Contains("its cause is in other code", same.Output);
            var symbol = await new ReplaceSymbolTool().Run(ctx, new { path = "src/Stock.cs", symbol = "Free", new_code = code });
            Assert.True(symbol.IsError);
            Assert.Contains("src/Stock.cs has exactly this code already", symbol.Output);
            Assert.Equal(2, ctx.Stats["edit.unchanged"]);

            // Comments may be what the user wants, so the edit is made; the model must not take it for a fix.
            var comment = await new EditTool().Run(ctx, new { path = "src/Stock.cs", old_string = code, new_string = "    // Ignores case.\n" + code });
            Assert.False(comment.IsError);
            Assert.Contains("the program does the same as before", comment.Output);
            var real = await new EditTool().Run(ctx, new { path = "src/Stock.cs", old_string = code, new_string = "    int Free(string id) => OnHand(id);" });
            Assert.DoesNotContain("the same as before", real.Output);
        }

        [Fact]
        public async Task An_edit_sent_twice_is_told_that_it_is_made_already()
        {
            using var repo = new TempRepo();
            repo.Write("src/Stock.cs", "class Stock\n{\n    int Free(string id) => OnHand(id) - Reserved(id);\n}\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "src/Stock.cs" });
            var edit = new { path = "src/Stock.cs", old_string = "    int Free(string id) => OnHand(id) - Reserved(id);", new_string = "    int Free(string id) => OnHand(id, id) - Reserved(id);" };

            Assert.False((await new EditTool().Run(ctx, edit)).IsError);
            var again = await new EditTool().Run(ctx, edit);

            Assert.True(again.IsError);
            Assert.Contains("This edit is made already: new_string is in src/Stock.cs at line 3", again.Output);
            Assert.DoesNotContain("most similar", again.Output);
            Assert.Equal(1, ctx.Stats["edit.alreadyMade"]);
        }

        /// <summary>A model gave the text of one file with the path of another, eight times, and was shown similar lines of the wrong one.</summary>
        [Fact]
        public async Task An_edit_with_the_text_of_another_file_is_told_which_file_has_it()
        {
            using var repo = new TempRepo();
            repo.Write("src/Service.cs", "class Service\n{\n    int Days = 30;\n\n    void Place()\n    {\n    }\n}\n");
            repo.Write("src/Issuer.cs", "class Issuer\n{\n    void Issue()\n    {\n        var due = Today.AddDays(DaysToPay);\n    }\n}\n");
            repo.Write("docs/notes.md", "var due = Today.AddDays(DaysToPay);\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "src/Service.cs" });

            // Not read yet: found among the files of the same kind.
            var edit = new { path = "src/Service.cs", old_string = "    var due = Today.AddDays(DaysToPay);", new_string = "    var due = Today;" };
            var unread = await new EditTool().Run(ctx, edit);
            Assert.True(unread.IsError);
            Assert.Contains("old_string is not in src/Service.cs, but it is in src/Issuer.cs (line 5)", unread.Output);
            Assert.Contains("with path \"src/Issuer.cs\" after reading that file", unread.Output);
            Assert.DoesNotContain("notes.md", unread.Output);

            await new ReadTool().Run(ctx, new { path = "src/Issuer.cs" });
            var read = await new EditTool().Run(ctx, edit);
            Assert.Contains("with path \"src/Issuer.cs\".", read.Output);
            Assert.Equal(2, ctx.Stats["edit.otherFile"]);
            Assert.False((await new EditTool().Run(ctx, new { path = "src/Issuer.cs", edit.old_string, edit.new_string })).IsError);

            // In no file, or too short to say anything: the similar lines of the file itself.
            Assert.Contains("most similar text", (await new EditTool().Run(ctx, new { path = "src/Service.cs", old_string = "int Days = 31;", new_string = "int Days = 3;" })).Output);
            Assert.Contains("old_string was not found in the file", (await new EditTool().Run(ctx, new { path = "src/Service.cs", old_string = "Issue()", new_string = "X()" })).Output);
        }

        [Fact]
        public async Task Edit_requires_a_read_first_and_detects_external_changes()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "hello\n");
            var ctx = repo.Context();
            var edit = new EditTool();

            var blocked = await edit.Run(ctx, new { path = "a.txt", old_string = "hello", new_string = "bye" });
            Assert.True(blocked.IsError);
            Assert.StartsWith("ERROR: Nothing was changed: you did not read a.txt. This is what it has now, you need not read it:\na.txt (lines 1-1 of 1)\n    1| hello\n", blocked.Output);
            Assert.Equal("hello\n", repo.Read("a.txt"));
            Assert.Equal(1, ctx.Stats[AgentStats.EditShownFirst]);

            // The file was shown, so the same call goes through now; and a change from outside is shown too.
            Assert.False((await edit.Run(ctx, new { path = "a.txt", old_string = "hello", new_string = "hello" + "!" })).IsError);
            File.WriteAllText(repo.Path_("a.txt"), "hello world\n");
            File.SetLastWriteTimeUtc(repo.Path_("a.txt"), DateTime.UtcNow.AddMinutes(1));
            var stale = await edit.Run(ctx, new { path = "a.txt", old_string = "hello", new_string = "bye" });
            Assert.Contains("a.txt is not as you read it, it changed on disk since then. This is what it has now, you need not read it:\na.txt (lines 1-1 of 1)\n    1| hello world\n", stale.Output);
        }

        [Fact]
        public async Task Of_a_long_file_only_the_declaration_to_replace_is_shown()
        {
            using var repo = new TempRepo();
            repo.Write("Long.cs", "class Long\n{\n    int A() => 1;\n" + string.Concat(Enumerable.Range(0, 300).Select(i => $"    int M{i}() => {i};\n")) + "}\n");
            var replaced = await new ReplaceSymbolTool().Run(repo.Context(), new { path = "Long.cs", symbol = "A", new_code = "int A() => 2;" });
            Assert.True(replaced.IsError);
            Assert.Contains("Long.cs (lines 3-3 of 304)\n    3|     int A() => 1;\nCompare your code with it.", replaced.Output);
            Assert.DoesNotContain("M0", replaced.Output);
            Assert.EndsWith("Read Long.cs before modifying it.", (await new EditTool().Run(repo.Context(), new { path = "Long.cs", old_string = "int A() => 1;", new_string = "int A() => 2;" })).Output);
        }

        [Fact]
        public async Task Edit_detects_same_length_same_timestamp_external_change()
        {
            using var repo = new TempRepo();
            var file = repo.Write("a.txt", "old");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "a.txt" });
            var time = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "new");
            File.SetLastWriteTimeUtc(file, time);
            var result = await new WriteTool().Run(ctx, new { path = "a.txt", content = "overwrite" });
            Assert.True(result.IsError);
            Assert.Equal("new", repo.Read("a.txt"));
        }

        sealed class ConcurrentEditPrompt : NexaCoder.Core.Permissions.IApprovalPrompt
        {
            readonly Action _change;
            public ConcurrentEditPrompt(Action change) => _change = change;
            public Task<NexaCoder.Core.Permissions.ApprovalDecision> AskAsync(NexaCoder.Core.Permissions.PermissionRequest request, System.Threading.CancellationToken ct)
            {
                _change();
                return Task.FromResult(new NexaCoder.Core.Permissions.ApprovalDecision(NexaCoder.Core.Permissions.ApprovalAnswer.Yes));
            }
        }

        [Fact]
        public async Task Edit_and_create_recheck_disk_after_approval()
        {
            using var repo = new TempRepo();
            var file = repo.Write("a.txt", "old");
            var ctx = repo.Context(autoApprove: false, prompt: new ConcurrentEditPrompt(() => File.WriteAllText(file, "IDE")));
            await new ReadTool().Run(ctx, new { path = "a.txt" });
            Assert.True((await new WriteTool().Run(ctx, new { path = "a.txt", content = "overwrite" })).IsError);
            Assert.Equal("IDE", repo.Read("a.txt"));
            Assert.Empty(ctx.Backups.Changes);

            var fresh = repo.Context(autoApprove: false, prompt: new ConcurrentEditPrompt(() => repo.Write("new.txt", "IDE")));
            Assert.True((await new WriteTool().Run(fresh, new { path = "new.txt", content = "overwrite" })).IsError);
            Assert.Equal("IDE", repo.Read("new.txt"));
            Assert.Empty(fresh.Backups.Changes);
        }

        [Fact]
        public async Task Edit_preserves_crlf_reports_snippet_and_can_be_undone()
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "class A\r\n{\r\n    int x = 1;\r\n}\r\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "a.cs" });

            var result = await new EditTool().Run(ctx, new { path = "a.cs", old_string = "int x = 1;", new_string = "int x = 2;\nint y = 3;" });

            Assert.False(result.IsError, result.Output);
            Assert.Contains("Edited a.cs (+2 -1 lines)", result.Output);
            Assert.Contains("    4| int y = 3;", result.Output);
            Assert.Equal("class A\r\n{\r\n    int x = 2;\r\nint y = 3;\r\n}\r\n", repo.Read("a.cs"));

            var undo = new UndoManager(new AgentSession(), ctx);
            undo.Undo(undo.PlanUndo()!);
            Assert.Equal("class A\r\n{\r\n    int x = 1;\r\n}\r\n", repo.Read("a.cs"));
        }

        [Fact]
        public async Task A_long_change_shows_its_first_and_last_lines()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "top\nold\nbottom\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "a.txt" });

            var result = await new EditTool().Run(ctx, new { path = "a.txt", old_string = "old", new_string = string.Join("\n", Enumerable.Range(1, 30).Select(i => "n" + i)) });

            Assert.Contains("Lines 1-32 now:\n    1| top\n    2| n1\n    3| n2\n    4| n3\n    5| n4\n    6| n5\n     ...\n   27| n26\n", result.Output);
            Assert.EndsWith("   31| n30\n   32| bottom\n", result.Output);
            Assert.DoesNotContain("n6\n", result.Output.Replace("n26\n", ""));
        }

        [Fact]
        public async Task Edit_reports_only_new_syntax_errors()
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "class A { void M() { int x = 1 } }\n"); // already broken: missing ;
            var config = new NexaConfig();
            config.Agent.SyntaxCheck = "warn";
            var ctx = repo.Context(config: config);
            await new ReadTool().Run(ctx, new { path = "a.cs" });

            var ok = await new EditTool().Run(ctx, new { path = "a.cs", old_string = "void M()", new_string = "void Run()" });
            Assert.DoesNotContain("WARNING", ok.Output);

            var bad = await new EditTool().Run(ctx, new { path = "a.cs", old_string = "void Run()", new_string = "void Run(" });
            Assert.Contains("WARNING", bad.Output);
            Assert.Contains("CS1026", bad.Output);
        }

        [Fact]
        public async Task An_edit_that_breaks_the_syntax_is_refused_with_what_it_would_have_been()
        {
            using var repo = new TempRepo();
            const string code = "class A\n{\n    int M()\n    {\n        return 1;\n    }\n}\n";
            repo.Write("a.cs", code);
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "a.cs" });

            var result = await new EditTool().Run(ctx, new { path = "a.cs", old_string = "        return 1;", new_string = "        if (true)\n        {\n        return 1;" });
            Assert.True(result.IsError);
            Assert.StartsWith("ERROR: a.cs was not changed: the change would add C# syntax errors.\n  line ", result.Output);
            Assert.Contains("It would have read:\n", result.Output);
            Assert.Contains("    7|         return 1;\n", result.Output);
            Assert.Equal(code, repo.Read("a.cs"));

            var created = await new WriteTool().Run(ctx, new { path = "b.cs", content = "class B\n{\n" });
            Assert.True(created.IsError);
            Assert.StartsWith("ERROR: b.cs was not created: the content has C# syntax errors.\n", created.Output);
            Assert.False(System.IO.File.Exists(repo.Path_("b.cs")));
            Assert.Equal(2, ctx.Stats["edit.brokenSyntax"]);

            // A file that is broken already can still be changed, and put right.
            repo.Write("c.cs", "class C { void M() { int x = 1 } }\n");
            await new ReadTool().Run(ctx, new { path = "c.cs" });
            Assert.False((await new EditTool().Run(ctx, new { path = "c.cs", old_string = "void M()", new_string = "void Run()" })).IsError);
            Assert.False((await new EditTool().Run(ctx, new { path = "c.cs", old_string = "x = 1", new_string = "x = 1;" })).IsError);
        }

        [Theory]
        // The brace after old_string is written once more, as small models do.
        [InlineData("        return 1;", "        return 2;\n    }\n\n    int N()\n    {\n        return 3;\n    }")]
        [InlineData("return 1;", "return 2;\n    }\n\n    int N()\n    {\n        return 3;\n    }")]
        [InlineData("        return 1;\n", "        return 2;\n    }\n\n    int N()\n    {\n        return 3;\n    }\n")]
        // The lines before it.
        [InlineData("        return 1;\n    }", "    int M()\n    {\n        return 2;\n    }\n\n    int N()\n    {\n        return 3;\n    }")]
        [InlineData("return 1;\n    }", "    {\n        return 2;\n    }\n\n    int N()\n    {\n        return 3;\n    }")]
        public async Task Lines_next_to_old_string_are_not_written_twice(string old, string now)
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "class A\n{\n    int M()\n    {\n        return 1;\n    }\n}\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "a.cs" });
            var result = await new EditTool().Run(ctx, new { path = "a.cs", old_string = old, new_string = now });
            Assert.False(result.IsError, result.Output);
            Assert.Contains("were not repeated", result.Output);
            Assert.Equal("class A\n{\n    int M()\n    {\n        return 2;\n    }\n\n    int N()\n    {\n        return 3;\n    }\n}\n", repo.Read("a.cs"));
        }

        [Theory]
        // old_string ends with the brace of the class, new_string with that of its new method.
        [InlineData("            return 1;\n        }\n    }", "            return 1;\n        }\n\n        int N()\n        {\n            return 3;\n        }")]
        [InlineData("            return 1;\n        }\n    }\n", "            return 1;\n        }\n\n        int N()\n        {\n            return 3;\n        }\n")]
        // Two of them.
        [InlineData("            return 1;\n        }\n    }", "            return 1;\n        }\n\n        int N()\n        {\n            return 3;")]
        public async Task Closing_lines_that_new_string_left_out_are_kept(string old, string now)
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "namespace S\n{\n    class A\n    {\n        int M()\n        {\n            return 1;\n        }\n    }\n}\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "a.cs" });
            var result = await new EditTool().Run(ctx, new { path = "a.cs", old_string = old, new_string = now });
            Assert.False(result.IsError, result.Output);
            Assert.Contains("which new_string left out, were kept", result.Output);
            Assert.Equal(1, ctx.Stats["edit.closingKept"]);
            Assert.Equal("namespace S\n{\n    class A\n    {\n        int M()\n        {\n            return 1;\n        }\n\n        int N()\n        {\n            return 3;\n        }\n    }\n}\n", repo.Read("a.cs"));
        }

        [Theory]
        // The new method is not closed: with the brace of the class it would be, and N would stand where it does not belong.
        [InlineData("        return 1;\n    }\n}", "        return 1;\n    }\n\n    int N()\n    {\n        if (true)\n        {\n            return 3;\n    }")]
        // A brace is missing that old_string does not have either.
        [InlineData("        return 1;", "        if (true)\n        {\n            return 1;")]
        public async Task A_brace_that_is_missing_elsewhere_is_not_made_up(string old, string now)
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "class A\n{\n    int M()\n    {\n        return 1;\n    }\n}\n");
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "a.cs" });
            var result = await new EditTool().Run(ctx, new { path = "a.cs", old_string = old, new_string = now });
            Assert.StartsWith("ERROR: a.cs was not changed: the change would add C# syntax errors.", result.Output);
            Assert.Equal(0, ctx.Stats["edit.closingKept"]);
        }

        [Fact]
        public async Task Denied_edit_passes_feedback_to_the_model()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\n");
            var prompt = new FixedApproval(ApprovalAnswer.No, "keep it as is");
            var ctx = repo.Context(autoApprove: false, prompt: prompt);
            await new ReadTool().Run(ctx, new { path = "a.txt" });

            var result = await new EditTool().Run(ctx, new { path = "a.txt", old_string = "one", new_string = "two" });

            Assert.True(result.IsError);
            Assert.Contains("keep it as is", result.Output);
            Assert.Contains("-one", Assert.Single(prompt.Requests).Preview);
            Assert.Equal("one\n", repo.Read("a.txt"));
        }

        [Fact]
        public async Task Files_outside_the_repository_are_read_without_asking_but_not_changed()
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            var outside = other.Write("x.txt", "needle one\n");
            other.Write(".env", "needle=1\n");
            other.Write(".ssh/config", "needle two\n");
            var key = other.Write("tool/nexacoder.json", "needle three\n");
            var prompt = new FixedApproval(ApprovalAnswer.No);

            // Also with the "external_directory": "ask" that the settings file of an earlier version has.
            var config = new NexaConfig { DefaultPermissions = { ["external_directory"] = PermissionEffect.Ask } };
            var ctx = repo.Context(autoApprove: false, prompt: prompt, config: config);

            Assert.Contains("needle one", (await new ReadTool().Run(ctx, new { path = outside })).Output);
            var found = (await new GrepTool().Run(ctx, new { pattern = "needle", path = other.Root })).Output;
            Assert.Contains("needle one", found);
            Assert.DoesNotContain("needle two", found);
            Assert.DoesNotContain("needle three", found);
            Assert.DoesNotContain("needle=1", found);
            Assert.Contains("x.txt", (await new GlobTool().Run(ctx, new { pattern = "*.txt", path = other.Root })).Output);
            Assert.True(RequestFolders.MayRead(ctx, other.Root));
            Assert.Empty(prompt.Requests);

            // What holds passwords and keys is asked about, and so is every change.
            foreach (var path in new[] { key, other.Path_(".ssh/config"), other.Path_(".ssh") }) Assert.True((await new ReadTool().Run(ctx, new { path })).IsError);
            Assert.Equal(new[] { "external_read", "external_read", "external_read" }, prompt.Requests.Select(r => r.Action));
            Assert.True((await new WriteTool().Run(ctx, new { path = other.Path_("new.txt"), content = "x\n" })).IsError);
            Assert.Equal("external_directory", prompt.Requests.Last().Action);
            Assert.False(File.Exists(other.Path_("new.txt")));
        }

        [Theory]
        [InlineData("defaults", "external_read", PermissionEffect.Ask)]
        [InlineData("defaults", "external_directory", PermissionEffect.Deny)]
        [InlineData("rule", "external_directory", PermissionEffect.Ask)]
        [InlineData("rule", "external_read", PermissionEffect.Deny)]
        public async Task Reading_outside_the_repository_can_be_asked_about_or_blocked(string where, string action, PermissionEffect effect)
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            var outside = other.Write("x.txt", "needle\n");
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var config = new NexaConfig();
            if (where == "defaults") config.DefaultPermissions[action] = effect;
            else config.Permissions.Add(new PermissionRule(action, PathUtil.ToSlash(other.Root) + "{,/**}", effect));
            var ctx = repo.Context(autoApprove: false, prompt: prompt, config: config);
            Assert.False(RequestFolders.MayRead(ctx, other.Root));

            var read = await new ReadTool().Run(ctx, new { path = outside });
            var found = await new GrepTool().Run(ctx, new { pattern = "needle", path = other.Root });

            Assert.Equal(effect == PermissionEffect.Deny, read.IsError);
            Assert.Equal(effect == PermissionEffect.Deny, found.IsError);
            Assert.Equal(effect == PermissionEffect.Deny ? 0 : 2, prompt.Requests.Count);
            if (effect == PermissionEffect.Ask) Assert.Contains("x.txt", found.Output); // approved: its files are searched
        }

        [Fact]
        public void After_web_content_a_server_is_not_opened_without_asking()
        {
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), null, autoApprove: true);
            Assert.True(engine.CanProceedWithoutPrompt("external_read", "//server/share/a.cs"));
            engine.UntrustedInput = true;
            Assert.False(engine.CanProceedWithoutPrompt("external_read", "//server/share/a.cs"));
            Assert.True(engine.CanProceedWithoutPrompt("external_read", "D:/work/a.cs"));
        }

        [Fact]
        public async Task Write_creates_new_files_and_overwrites_read_ones()
        {
            using var repo = new TempRepo();
            var ctx = repo.Context();
            var write = new WriteTool();

            var created = await write.Run(ctx, new { path = "src/New.cs", content = "class New { }\n" });
            Assert.Contains("Created src/New.cs", created.Output);

            var overwrite = await write.Run(ctx, new { path = "src/New.cs", content = "class New { int x; }\n" });
            Assert.False(overwrite.IsError, overwrite.Output);
            Assert.Equal("class New { int x; }\n", repo.Read("src/New.cs"));
        }

        [Fact]
        public async Task Grep_finds_matches_respects_gitignore_and_skips_protected_files()
        {
            using var repo = new TempRepo();
            repo.Write(".gitignore", "ignored/\n");
            repo.Write("src/a.cs", "var token = Get();\n");
            repo.Write("ignored/b.cs", "var token = 1;\n");
            repo.Write(".env", "token=abc\n");
            var ctx = repo.Context();

            var result = await new GrepTool().Run(ctx, new { pattern = "token" });

            Assert.Contains("src/a.cs:1: var token = Get();", result.Output);
            Assert.DoesNotContain("ignored/", result.Output);
            Assert.DoesNotContain("abc", result.Output);
            Assert.Contains("(not searched: 1 protected files)", result.Output);
        }

        [Fact]
        public async Task Grep_falls_back_to_literal_search_for_invalid_regex()
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "Call(x\n");
            var result = await new GrepTool().Run(repo.Context(), new { pattern = "Call(", include = "*.cs" });
            Assert.Contains("searched as plain text", result.Output);
            Assert.Contains("a.cs:1:", result.Output);
        }

        [Fact]
        public async Task Glob_matches_names_at_any_depth()
        {
            using var repo = new TempRepo();
            repo.Write("a/b/X.csproj", "");
            repo.Write("Y.csproj", "");
            repo.Write("obj/Z.csproj", "");

            var result = await new GlobTool().Run(repo.Context(), new { pattern = "*.csproj" });

            Assert.Contains("a/b/X.csproj", result.Output);
            Assert.Contains("Y.csproj", result.Output);
            Assert.DoesNotContain("Z.csproj", result.Output);
        }
    }
}
