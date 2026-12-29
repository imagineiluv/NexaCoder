using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files.Sqlite;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using NexaCoder.Desktop.Text;
using NexaCoder.Tools;
using NexaCoder.Tools.Sqlite;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Reading and changing SQLite database files.</summary>
    public class SqliteTests
    {
        const string Shop =
            "CREATE TABLE Customer (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);\n" +
            "CREATE TABLE Orders (Id INTEGER PRIMARY KEY, CustomerId INTEGER REFERENCES Customer(Id), State TEXT, Total REAL, Note TEXT);\n" +
            "CREATE INDEX IX_State ON Orders(State);\n" +
            "CREATE VIEW OpenOrders AS SELECT * FROM Orders WHERE State = 'open';\n" +
            "INSERT INTO Customer VALUES (1, '김하늘'), (2, 'Lee');\n" +
            "INSERT INTO Orders VALUES (1, 1, 'open', 12, NULL), (2, 1, 'done', 7.5, 'a|b'), (3, 2, 'open', 30, '');";

        static string Create(TempRepo repo, string name = "shop.db", string sql = Shop)
        {
            using var database = SqliteDatabase.OpenForWriting(repo.Path_(name), create: true);
            database.Run(sql);
            return repo.Path_(name);
        }

        static List<string> Values(string path, string sql)
        {
            using var database = SqliteDatabase.OpenForReading(path);
            return database.Rows(sql).Select(r => string.Join("|", r.Select(c => c ?? "NULL"))).ToList();
        }

        static ToolContext Asking(TempRepo repo, IApprovalPrompt prompt, NexaConfig? config = null) => repo.Context(autoApprove: false, prompt: prompt, config: config);

        [Fact]
        public async Task Read_shows_the_tables_with_their_first_rows()
        {
            using var repo = new TempRepo();
            Create(repo);

            var result = await new ReadTool().Run(repo.Context(), new { path = "shop.db" });

            Assert.False(result.IsError, result.Output);
            Assert.StartsWith("shop.db (SQLite database: 2 tables, 1 view, 1 index)\nCREATE TABLE Customer (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);\n-- 2 rows, such as:\nId | Name\n1 | 김하늘\n2 | Lee\n", result.Output);
            Assert.Contains("-- 3 rows, such as:\nId | CustomerId | State | Total | Note\n1 | 1 | open | 12.0 | NULL\n2 | 1 | done | 7.5 | a\\|b\n", result.Output);
            Assert.Contains("CREATE VIEW OpenOrders", result.Output);
            Assert.EndsWith("Read rows with sheet=\"Customer\". SQL: sqlite_query reads, sqlite_execute changes rows and tables.", result.Output);
        }

        [Fact]
        public async Task Read_shows_the_rows_of_a_table_page_by_page()
        {
            using var repo = new TempRepo();
            Create(repo);
            var read = new ReadTool();

            var all = await read.Run(repo.Context(), new { path = "shop.db", sheet = "orders" });
            Assert.Equal("shop.db (rows 1-3 of 3) table Orders\n     | Id | CustomerId | State | Total | Note\n    1| 1 | 1 | open | 12.0 | NULL\n    2| 2 | 1 | done | 7.5 | a\\|b\n    3| 3 | 2 | open | 30.0 | ''", all.Output);

            var one = await read.Run(repo.Context(), new { path = "shop.db", sheet = "Orders", offset = 2, limit = 1 });
            Assert.Contains("(rows 2-2 of 3)", one.Output);
            Assert.Contains("Continue with offset=3", one.Output);
            Assert.DoesNotContain("| open |", one.Output);

            var past = await read.Run(repo.Context(), new { path = "shop.db", sheet = "Orders", offset = 9 });
            Assert.Equal("Row 9 is past the end of table Orders (3 rows).", past.Output.Replace("ERROR: ", ""));
            var none = await read.Run(repo.Context(), new { path = "shop.db", sheet = "Order" });
            Assert.True(none.IsError);
            Assert.Contains("has no table 'Order'. Its tables: Customer, Orders, OpenOrders.", none.Output);
        }

        [Fact]
        public async Task A_database_is_known_by_its_content_not_only_by_its_name()
        {
            using var repo = new TempRepo();
            Create(repo, "state.bin");
            repo.Write("notes.db", "just text\n");
            File.WriteAllBytes(repo.Path_("empty.db"), new byte[0]);
            var read = new ReadTool();

            Assert.Contains("(SQLite database: 2 tables", (await read.Run(repo.Context(), new { path = "state.bin" })).Output);
            Assert.Contains("just text", (await read.Run(repo.Context(), new { path = "notes.db" })).Output);
            Assert.Contains("no tables", (await read.Run(repo.Context(), new { path = "empty.db" })).Output);
            var query = await new SqliteQueryTool().Run(repo.Context(), new { path = "notes.db", sql = "SELECT 1" });
            Assert.True(query.IsError);
            Assert.Contains("is not a SQLite database", query.Output);
        }

        [Fact]
        public async Task A_query_returns_a_table_and_cannot_change_anything()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var before = File.ReadAllBytes(path);
            var tool = new SqliteQueryTool();
            var context = repo.Context(autoApprove: false);

            var sums = await tool.Run(context, new { path = "shop.db", sql = "SELECT c.Name, sum(o.Total) AS Sum FROM Orders o JOIN Customer c ON c.Id = o.CustomerId GROUP BY c.Id ORDER BY 2 DESC" });
            Assert.Equal("shop.db: 2 rows\nName | Sum\nLee | 30.0\n김하늘 | 19.5", sums.Output);
            Assert.Equal("shop.db: no rows (Id)", (await tool.Run(context, new { path = "shop.db", sql = "SELECT Id FROM Orders WHERE Id > 10" })).Output);
            Assert.Contains("1 row\ncid", (await tool.Run(context, new { path = "shop.db", sql = "PRAGMA table_info(Customer)" })).Output.Replace("2 rows", "1 row"));

            foreach (var sql in new[] { "DELETE FROM Orders", "SELECT 1; DROP TABLE Orders", "VACUUM INTO 'copy.db'", "ATTACH 'other.db' AS o", "PRAGMA journal_mode = WAL" })
            {
                var refused = await tool.Run(context, new { path = "shop.db", sql });
                Assert.True(refused.IsError, sql + ": " + refused.Output);
            }

            Assert.Contains("use sqlite_execute", (await tool.Run(context, new { path = "shop.db", sql = "DELETE FROM Orders" })).Output);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(new[] { "shop.db" }, Directory.GetFiles(repo.Root, "*.db*").Select(Path.GetFileName));
        }

        [Theory]
        [InlineData("SELECT * FROM Order1", "no such table: Order1. Did you mean Orders? Its tables: Customer, Orders, OpenOrders.")]
        [InlineData("SELECT Status FROM Orders", "no such column: Status. Columns of Orders: Id, CustomerId, State, Total, Note.")]
        [InlineData("SELECT TOP 5 * FROM Orders", "SQLite has no TOP: write LIMIT at the end.")]
        [InlineData("-- nothing", "There is no statement in sql.")]
        public async Task An_error_says_which_names_there_are(string sql, string expected)
        {
            using var repo = new TempRepo();
            Create(repo);
            var result = await new SqliteQueryTool().Run(repo.Context(), new { path = "shop.db", sql });
            Assert.True(result.IsError);
            Assert.Contains(expected, result.Output);
        }

        [Fact]
        public async Task Many_rows_and_long_values_are_cut_with_a_way_to_the_rest()
        {
            using var repo = new TempRepo();
            Create(repo, sql: "CREATE TABLE T (A TEXT, B BLOB); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 9000) INSERT INTO T SELECT 'row ' || i, zeroblob(40) FROM n; UPDATE T SET A = printf('%.*c', 9000, 'x') WHERE rowid = 1;");
            var result = await new SqliteQueryTool().Run(repo.Context(), new { path = "shop.db", sql = "SELECT * FROM T" });
            Assert.Contains("the first ", result.Output);
            Assert.Contains("... more rows. Pick, count or sum them in SQL", result.Output);
            Assert.Contains("substr(column, start, length)", result.Output);
            Assert.Contains("row 2 | x'00000000000000000000000000000000...' (40 bytes)\n", result.Output);
            Assert.True(result.Output.Length < 80_000, result.Output.Length.ToString());
        }

        [Fact]
        public async Task An_endless_query_is_stopped()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            using var stop = new CancellationTokenSource(300);
            var args = new ToolArgs(new System.Text.Json.Nodes.JsonObject { ["path"] = "shop.db", ["sql"] = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n" });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqliteQueryTool().ExecuteAsync(args, repo.Context(), stop.Token));

            using var database = SqliteDatabase.OpenForReading(path);
            using var limit = database.Limit(TimeSpan.FromMilliseconds(200), CancellationToken.None);
            Assert.Contains("stopped after 0.2 seconds", Assert.Throws<SqliteException>(() => database.Number("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n")).Message);
        }

        [Fact]
        public async Task The_question_shows_the_rows_that_change()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var prompt = new FixedApproval(ApprovalAnswer.Yes);

            var result = await new SqliteExecuteTool().Run(Asking(repo, prompt), new { path = "shop.db", sql = "UPDATE Orders SET State = 'closed' WHERE State = 'open';\nDELETE FROM Orders WHERE Id = 2;" });

            Assert.False(result.IsError, result.Output);
            var request = Assert.Single(prompt.Requests);
            Assert.Equal("edit", request.Action);
            Assert.Equal("Change shop.db: 2 rows changed, 1 removed in Orders", request.Title);
            Assert.StartsWith("  UPDATE Orders SET State = 'closed' WHERE State = 'open';\n  DELETE FROM Orders WHERE Id = 2;\n--- a/shop.db\n+++ b/shop.db\n@@ table Orders: Id | CustomerId | State | Total | Note @@\n", request.Preview);
            Assert.Contains("-1 | 1 | open | 12.0 | NULL\n+1 | 1 | closed | 12.0 | NULL\n", request.Preview);
            Assert.Contains("-2 | 1 | done | 7.5 | a\\|b\n", request.Preview);
            Assert.StartsWith("Changed shop.db (2 rows changed, 1 removed in Orders).\n@@ table Orders", result.Output);
            Assert.Equal(new[] { "1|closed", "3|closed" }, Values(path, "SELECT Id, State FROM Orders"));
        }

        [Fact]
        public async Task A_no_leaves_the_file_as_it_is()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var before = File.ReadAllBytes(path);
            var context = Asking(repo, new FixedApproval(ApprovalAnswer.No));
            Assert.True((await new SqliteExecuteTool().Run(context, new { path = "shop.db", sql = "DROP TABLE Orders" })).IsError);
            Assert.True((await new SqliteExecuteTool().Run(context, new { path = "new.db", sql = "CREATE TABLE A (X)" })).IsError);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.False(File.Exists(repo.Path_("new.db")));
            Assert.Empty(context.Backups.Changes);
        }

        [Theory]
        [InlineData("INSERT INTO Customer VALUES (3, 'Park'); INSERT INTO Customer VALUES (1, 'twice');", "UNIQUE constraint failed: Customer.Id")]
        [InlineData("INSERT INTO Orders (CustomerId) VALUES (99);", "FOREIGN KEY constraint failed")]
        [InlineData("UPDATE Orders SET Status = 'x'", "Columns of Orders: Id, CustomerId, State, Total, Note.")]
        [InlineData("ATTACH 'other.db' AS o; CREATE TABLE o.T (A)", "ATTACH is not possible")]
        [InlineData("VACUUM INTO 'copy.db'", "VACUUM INTO writes another file")]
        [InlineData("DELETE FROM Orders; ROLLBACK", "ROLLBACK is not needed")]
        public async Task A_mistake_is_found_without_asking_and_nothing_changes(string sql, string expected)
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var before = File.ReadAllBytes(path);
            var prompt = new FixedApproval(ApprovalAnswer.Yes);

            var result = await new SqliteExecuteTool().Run(Asking(repo, prompt), new { path = "shop.db", sql });

            Assert.True(result.IsError, result.Output);
            Assert.Contains(expected, result.Output);
            Assert.Contains("Nothing was changed.", result.Output);
            Assert.Empty(prompt.Requests);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(new[] { "shop.db" }, Directory.GetFiles(repo.Root, "*.db*").Select(Path.GetFileName));
        }

        [Fact]
        public async Task What_changes_nothing_is_told_without_asking()
        {
            using var repo = new TempRepo();
            Create(repo);
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var tool = new SqliteExecuteTool();
            Assert.Contains("no row matches the condition", (await tool.Run(Asking(repo, prompt), new { path = "shop.db", sql = "DELETE FROM Orders WHERE State = 'Open'" })).Output);
            Assert.Contains("like this already", (await tool.Run(Asking(repo, prompt), new { path = "shop.db", sql = "CREATE TABLE IF NOT EXISTS Orders (Id)" })).Output);
            Assert.Contains("3 rows", (await tool.Run(Asking(repo, prompt), new { path = "shop.db", sql = "SELECT * FROM Orders" })).Output);
            Assert.Empty(prompt.Requests);
        }

        [Fact]
        public async Task A_new_database_is_created_and_undo_deletes_it()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("sqlite_execute", new { path = "data/new.db", sql = "BEGIN; CREATE TABLE A (X TEXT); INSERT INTO A VALUES ('1'); COMMIT;" })
                .ThenAnswer("Created.");
            var (agent, context) = Agent(repo, llm);

            await agent.RunAsync("sqlite 파일 data/new.db를 만들어 주세요", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("Created data/new.db (1 row added in A; schema).", llm.Requests[1].Messages.Last().Content);
            Assert.Equal(new[] { "1" }, Values(repo.Path_("data/new.db"), "SELECT X FROM A"));
            agent.Undo.Undo(agent.Undo.PlanUndo()!);
            Assert.False(File.Exists(repo.Path_("data/new.db")));

            var wrong = await new SqliteExecuteTool().Run(context, new { path = "Program.cs", sql = "CREATE TABLE A (X)" });
            Assert.Contains("needs a name that ends in .db or .sqlite", wrong.Output);
        }

        static (CodingAgent Agent, ToolContext Context) Agent(TempRepo repo, ScriptedLlm llm, bool router = false)
        {
            var config = new NexaConfig();
            config.Build.Verify = "off";
            config.Agent.Router.Enabled = router;
            var context = repo.Context(config: config);
            return (new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")), context);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // changes go to a log beside the file
        public async Task Undo_and_redo_put_the_rows_back(bool log)
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            if (log)
            {
                using var database = SqliteDatabase.OpenForWriting(path);
                database.Run("PRAGMA journal_mode = WAL");
            }

            var before = File.ReadAllBytes(path);
            var llm = new ScriptedLlm()
                .ThenCall("sqlite_execute", new { path = "shop.db", sql = "DELETE FROM Orders WHERE Id = 1" })
                .ThenCall("sqlite_execute", new { path = "shop.db", sql = "ALTER TABLE Orders ADD COLUMN Due TEXT" })
                .ThenAnswer("done");
            var (agent, context) = Agent(repo, llm);
            await agent.RunAsync("change shop.db", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(new[] { "2|NULL", "3|NULL" }, Values(path, "SELECT Id, Due FROM Orders ORDER BY Id"));

            var diff = agent.Undo.ChangedFiles().Single().Diff("shop.db");
            Assert.Contains("@@ schema @@\n", diff.Text);
            Assert.Contains("-1 | 1 | open | 12.0 | NULL\n", diff.Text);

            agent.Undo.Undo(agent.Undo.PlanUndo()!);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(new[] { "1", "2", "3" }, Values(path, "SELECT Id FROM Orders ORDER BY Id"));
            agent.Undo.Redo(agent.Undo.PlanRedo()!);
            Assert.Equal(new[] { "2|NULL", "3|NULL" }, Values(path, "SELECT Id, Due FROM Orders ORDER BY Id"));
            Assert.Equal(new[] { "shop.db" }, Directory.GetFiles(repo.Root, "*.db*").Select(Path.GetFileName));
        }

        [Fact]
        public async Task A_database_that_another_program_has_open_is_read_changed_and_restored()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            using var other = SqliteDatabase.OpenForWriting(path);
            other.Run("PRAGMA journal_mode = WAL; UPDATE Orders SET State = 'late' WHERE Id = 3;"); // only in the log so far
            var llm = new ScriptedLlm().ThenCall("sqlite_execute", new { path = "shop.db", sql = "UPDATE Orders SET Total = 1 WHERE State = 'late'" }).ThenAnswer("done");
            var (agent, _) = Agent(repo, llm);

            Assert.Contains("| late |", (await new ReadTool().Run(repo.Context(), new { path = "shop.db", sheet = "Orders" })).Output);
            await agent.RunAsync("change shop.db", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(1, other.Number("SELECT Total FROM Orders WHERE Id = 3"));

            agent.Undo.Undo(agent.Undo.PlanUndo()!);
            Assert.Equal("30.0", other.Rows("SELECT Total FROM Orders WHERE Id = 3").Single()[0]);
            Assert.Equal("late", other.Rows("SELECT State FROM Orders WHERE Id = 3").Single()[0]);
        }

        [Fact]
        public async Task Other_rows_than_those_agreed_to_are_not_changed()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var prompt = new Meanwhile(() =>
            {
                using var other = SqliteDatabase.OpenForWriting(path);
                other.Run("UPDATE Orders SET State = 'open'");
            });

            var context = Asking(repo, prompt);
            var result = await new SqliteExecuteTool().Run(context, new { path = "shop.db", sql = "DELETE FROM Orders WHERE State = 'open'" });

            Assert.True(result.IsError);
            Assert.Contains("changed by another program in the meantime", result.Output);
            Assert.Equal(3, Values(path, "SELECT Id FROM Orders ORDER BY Id").Count);
            Assert.Empty(context.Backups.Changes);
        }

        [Theory]
        [InlineData("UPDATE Orders SET State = 'closed' WHERE State = 'open'", "UPDATE Orders SET State = 'open' WHERE Id = 2; UPDATE Orders SET State = 'done' WHERE Id = 1")] // another row
        [InlineData("UPDATE Orders SET State = 'closed' WHERE Id = 1", "UPDATE Orders SET Total = 99 WHERE Id = 1")] // the row has other values
        [InlineData("UPDATE Orders SET Total = (SELECT max(Total) FROM Orders) WHERE Id = 1", "UPDATE Orders SET Total = 31 WHERE Id = 3")] // it gets another value
        [InlineData("DELETE FROM Orders WHERE Id = (SELECT max(Id) FROM Orders)", "INSERT INTO Orders VALUES (9, 1, 'open', 1, NULL)")]
        [InlineData("INSERT INTO Customer(Name) VALUES ('Park')", "INSERT INTO Customer(Name) VALUES ('Choi')")] // another key
        public async Task The_same_number_of_other_rows_or_values_is_not_what_was_agreed_to(string sql, string meanwhile)
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var context = Asking(repo, new Meanwhile(() =>
            {
                using var other = SqliteDatabase.OpenForWriting(path);
                other.Run(meanwhile);
            }));
            var expected = new List<string>();
            using (var copy = SqliteDatabase.InMemory())
            {
                copy.Run(Shop);
                copy.Run(meanwhile);
                expected.AddRange(copy.Rows("SELECT * FROM Orders").Concat(copy.Rows("SELECT * FROM Customer")).Select(r => string.Join("|", r.Select(c => c ?? "NULL"))));
            }

            var result = await new SqliteExecuteTool().Run(context, new { path = "shop.db", sql });

            Assert.True(result.IsError, result.Output);
            Assert.Contains("changed by another program in the meantime", result.Output);
            Assert.Equal(expected, Values(path, "SELECT * FROM Orders").Concat(Values(path, "SELECT * FROM Customer")));
            Assert.Empty(context.Backups.Changes);
            Assert.Equal(new[] { "shop.db" }, Directory.GetFiles(repo.Root, "*.db*").Select(Path.GetFileName));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Other_programs_may_change_what_has_nothing_to_do_with_it(bool log)
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            using var other = SqliteDatabase.OpenForWriting(path);
            if (log) other.Run("PRAGMA journal_mode = WAL");
            var context = Asking(repo, new Meanwhile(() => other.Run("UPDATE Customer SET Name = 'Kim' WHERE Id = 1; UPDATE Orders SET Total = 8 WHERE Id = 2")));

            var result = await new SqliteExecuteTool().Run(context, new { path = "shop.db", sql = "UPDATE Orders SET State = 'closed' WHERE State = 'open'" });

            Assert.False(result.IsError, result.Output);
            Assert.StartsWith("Changed shop.db (2 rows changed in Orders).", result.Output);
            Assert.Equal(new[] { "1|closed|12.0", "2|done|8.0", "3|closed|30.0" }, Values(path, "SELECT Id, State, Total FROM Orders"));

            // The copy for /undo is of the moment before the change, with what the other program did.
            Assert.Equal(new[] { "1|open|12.0", "2|done|8.0", "3|open|30.0" }, Values(context.Backups.Changes.Single().Backup!, "SELECT Id, State, Total FROM Orders"));
        }

        [Fact]
        public async Task The_time_in_a_value_may_be_another_but_not_the_rows()
        {
            using var repo = new TempRepo();
            var path = Create(repo, sql: Shop + "CREATE TABLE Log (Id INTEGER PRIMARY KEY, At TEXT DEFAULT (strftime('%f', 'now')), Text TEXT);");
            var context = repo.Context();
            var tool = new SqliteExecuteTool();
            Task<ToolResult> Run(string sql) => tool.Run(context, new { path = "shop.db", sql });

            var result = await Run("UPDATE Orders SET Note = 'random ' || random() WHERE Id < 3");
            Assert.False(result.IsError, result.Output);
            foreach (var note in Values(path, "SELECT Note FROM Orders WHERE Id < 3")) Assert.Contains($"| {note}\n", result.Output + "\n"); // what is in the file, not what the trial had
            Assert.False((await Run("INSERT INTO Log(Text) VALUES ('a'), ('b')")).IsError);

            // One of a hundred rows by chance: twice the same is possible, but not every time.
            await Run("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 100) INSERT INTO Log(Text) SELECT 'row ' || i FROM n");
            var before = Values(path, "SELECT * FROM Log");
            string error = "";
            for (int i = 0; i < 5 && error.Length == 0; i++)
            {
                result = await Run("DELETE FROM Log WHERE Id = (SELECT Id FROM Log ORDER BY random() LIMIT 1)");
                if (result.IsError) error = result.Output;
                else before = Values(path, "SELECT * FROM Log");
            }

            Assert.Contains("picks other rows each time it runs", error);
            Assert.Contains("Name the rows by their key", error);
            Assert.Equal(before, Values(path, "SELECT * FROM Log"));
        }

        [Fact]
        public async Task Rows_without_a_key_and_rows_that_the_question_had_no_room_for_count_too()
        {
            using var repo = new TempRepo();
            var path = Create(repo, sql: "CREATE TABLE Plain (A, B); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 900) INSERT INTO Plain SELECT 'same', x'00' FROM n;");
            foreach (var meanwhile in new[] { "UPDATE Plain SET B = x'01' WHERE rowid = 890", "UPDATE Plain SET B = '00' WHERE rowid = 890" })
            {
                var context = Asking(repo, new Meanwhile(() =>
                {
                    using var other = SqliteDatabase.OpenForWriting(path);
                    other.Run(meanwhile);
                }));
                var result = await new SqliteExecuteTool().Run(context, new { path = "shop.db", sql = "UPDATE Plain SET A = 'other'" });
                Assert.Contains("changed by another program in the meantime", result.Output);
                Assert.Equal("900", Values(path, "SELECT count(*) FROM Plain WHERE A = 'same'").Single());
            }
        }

        [Theory]
        [InlineData("empty")]
        [InlineData("torn")]
        [InlineData("other")]
        public async Task Without_a_good_copy_nothing_is_changed(string how)
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var context = repo.Context();
            SqliteExecuteTool.AfterCopy = copy =>
            {
                if (how == "empty") File.WriteAllBytes(copy, Array.Empty<byte>());
                else if (how == "torn") File.WriteAllBytes(copy, File.ReadAllBytes(copy).Take(5000).ToArray());
                else
                {
                    using var database = SqliteDatabase.OpenForWriting(copy);
                    database.Run("DELETE FROM Customer WHERE Id = 2");
                }
            };
            try
            {
                var result = await new SqliteExecuteTool().Run(context, new { path = "shop.db", sql = "DELETE FROM Orders WHERE Id = 1" });
                Assert.True(result.IsError, result.Output);
                Assert.Contains("the copy for /undo cannot be read or does not have the same rows", result.Output);
                Assert.Contains("shop.db was not changed.", result.Output);
            }
            finally
            {
                SqliteExecuteTool.AfterCopy = null;
            }

            Assert.Equal(3, Values(path, "SELECT Id FROM Orders").Count);
            Assert.Empty(context.Backups.Changes);
        }

        [Fact]
        public async Task A_damaged_copy_is_not_put_back()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var (agent, context) = Agent(repo, new ScriptedLlm().ThenCall("sqlite_execute", new { path = "shop.db", sql = "DELETE FROM Orders WHERE Id = 1" }).ThenAnswer("done"));
            await agent.RunAsync("change shop.db", NullAgentObserver.Instance, CancellationToken.None);
            var copy = context.Backups.Changes.Single().Backup!;
            var good = File.ReadAllBytes(copy);
            var bad = good.ToArray();
            for (int i = 4096; i < bad.Length; i++) bad[i] = 0x5A;
            File.WriteAllBytes(copy, bad);

            var outcome = agent.Undo.Undo(agent.Undo.PlanUndo()!);
            Assert.Contains("the copy of it is damaged", Assert.Single(outcome.Failed));
            Assert.Equal(new[] { "2", "3" }, Values(path, "SELECT Id FROM Orders ORDER BY Id"));

            File.WriteAllBytes(copy, good);
            Assert.Empty(agent.Undo.Undo(agent.Undo.PlanUndo()!).Failed);
            Assert.Equal(new[] { "1", "2", "3" }, Values(path, "SELECT Id FROM Orders ORDER BY Id"));
        }

        sealed class Meanwhile : IApprovalPrompt
        {
            readonly Action _action;
            public Meanwhile(Action action) => _action = action;

            public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
            {
                _action();
                return Task.FromResult(new ApprovalDecision(ApprovalAnswer.Yes, null));
            }
        }

        [Fact]
        public async Task A_large_database_is_changed_without_a_trial_and_without_a_copy_which_the_question_says()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = Asking(repo, prompt);
            var (trial, backup) = (SqliteExecuteTool.MaxTrialBytes, SqliteExecuteTool.MaxBackupBytes);
            try
            {
                SqliteExecuteTool.MaxTrialBytes = 1;
                var tool = new SqliteExecuteTool();
                var result = await tool.Run(context, new { path = "shop.db", sql = "DELETE FROM Orders WHERE Id = 1; UPDATE Orders SET Total = 0" });
                Assert.Equal("Changed shop.db. Rows changed by each statement: DELETE 1, UPDATE 2.", result.Output);
                Assert.Contains("(not tried beforehand, as shop.db is large", prompt.Requests.Single().Preview);
                Assert.Single(context.Backups.Changes);

                var failed = await tool.Run(context, new { path = "shop.db", sql = "DELETE FROM Orders; DELETE FROM Nowhere" });
                Assert.Contains("no such table: Nowhere", failed.Output);
                Assert.Contains("shop.db was not changed.", failed.Output);
                Assert.Equal(2, Values(path, "SELECT Id FROM Orders").Count);
                Assert.Contains("2 rows", (await tool.Run(context, new { path = "shop.db", sql = "SELECT * FROM Orders" })).Output);

                SqliteExecuteTool.MaxBackupBytes = 1;
                var last = await tool.Run(context, new { path = "shop.db", sql = "DELETE FROM Orders" });
                Assert.Contains("/undo cannot take this back", prompt.Requests.Last().Preview);
                Assert.Contains("There is no copy of the database from before", last.Output);
                Assert.Single(context.Backups.Changes);
            }
            finally
            {
                (SqliteExecuteTool.MaxTrialBytes, SqliteExecuteTool.MaxBackupBytes) = (trial, backup);
            }
        }

        [Fact]
        public async Task A_database_that_another_program_is_writing_is_left_alone()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            using var other = SqliteDatabase.OpenForWriting(path);
            other.Run("BEGIN IMMEDIATE; DELETE FROM Orders");
            int wait = SqliteDatabase.BusyMilliseconds;
            try
            {
                SqliteDatabase.BusyMilliseconds = 100;
                var context = repo.Context();
                var result = await new SqliteExecuteTool().Run(context, new { path = "shop.db", sql = "DELETE FROM Customer WHERE Id = 9; INSERT INTO Customer VALUES (3, 'Park')" });
                Assert.True(result.IsError);
                Assert.Contains("another program is using the database", result.Output);
                Assert.Empty(context.Backups.Changes);
            }
            finally
            {
                SqliteDatabase.BusyMilliseconds = wait;
            }

            other.Run("ROLLBACK");
            Assert.Equal(new[] { "1", "2" }, Values(path, "SELECT Id FROM Customer ORDER BY Id"));
        }

        [Fact]
        public async Task Settings_and_vacuum_work_outside_of_a_transaction()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var tool = new SqliteExecuteTool();
            Assert.False((await tool.Run(repo.Context(), new { path = "shop.db", sql = "PRAGMA user_version = 7" })).IsError);
            Assert.Equal(new[] { "7" }, Values(path, "PRAGMA user_version"));
            var vacuum = await tool.Run(repo.Context(), new { path = "shop.db", sql = "VACUUM" });
            Assert.False(vacuum.IsError, vacuum.Output);

            // A table is rebuilt like this when a column cannot be changed.
            var rebuilt = await tool.Run(repo.Context(), new { path = "shop.db", sql = "PRAGMA foreign_keys = OFF; BEGIN; CREATE TABLE C2 (Id INTEGER PRIMARY KEY, Name TEXT, City TEXT); INSERT INTO C2 (Id, Name) SELECT Id, Name FROM Customer; DROP TABLE Customer; ALTER TABLE C2 RENAME TO Customer; COMMIT;" });
            Assert.False(rebuilt.IsError, rebuilt.Output);
            Assert.Equal(new[] { "1|김하늘|NULL", "2|Lee|NULL" }, Values(path, "SELECT * FROM Customer"));
        }

        [Fact]
        public async Task The_file_tools_do_not_write_text_into_a_database()
        {
            using var repo = new TempRepo();
            var path = Create(repo);
            var before = File.ReadAllBytes(path);
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "shop.db" });
            foreach (var result in new[]
            {
                await new WriteTool().Run(context, new { path = "shop.db", content = "x" }),
                await new WriteTool().Run(context, new { path = "other.sqlite", content = "x" }),
                await new EditTool().Run(context, new { path = "shop.db", old_string = "Orders", new_string = "Order" }),
            })
            {
                Assert.True(result.IsError);
                Assert.Contains("Use sqlite_execute", result.Output);
            }

            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.False(File.Exists(repo.Path_("other.sqlite")));
        }

        [Fact]
        public void The_difference_of_two_files_is_shown_by_rows()
        {
            using var repo = new TempRepo();
            const string Wide = "CREATE TABLE W (Id INTEGER PRIMARY KEY, A, B, C, D, E, F, G, H, I); CREATE TABLE NoKey (V TEXT COLLATE NOCASE); CREATE TABLE Pair (A, B, PRIMARY KEY (A, B)) WITHOUT ROWID;";
            var before = Create(repo, "1.db", Wide + "INSERT INTO W (Id, C) VALUES (1, 'x'); INSERT INTO NoKey VALUES ('a'), ('b'); INSERT INTO Pair VALUES (1, 1), (1, 2);");
            var after = Create(repo, "2.db", Wide + "INSERT INTO W (Id, C) VALUES (1, 'y'); INSERT INTO NoKey VALUES ('A'), ('b'); INSERT INTO Pair VALUES (1, 1), (1, 3); CREATE TABLE Extra (Z); INSERT INTO Extra VALUES (NULL);");

            var changes = SqliteDiff.Files(before, after, "x.db");

            Assert.True(changes.IsComplete);
            Assert.Equal(new[] { "1 row changed in W", "1 row changed in NoKey", "1 row added, 1 removed in Pair", "1 row added in Extra", "schema" }, changes.Tables);
            Assert.Contains("-Id=1 | C=x\n+Id=1 | C=y\n", changes.Diff.Text);
            Assert.Contains("@@ table NoKey: V @@\n-a\n+A\n", changes.Diff.Text);
            Assert.True(SqliteDiff.Files(before, before, "x.db").IsEmpty);
            Assert.Equal(3 + 2, SqliteDiff.Files(null, before, "x.db").Diff.Added - 3);
            Assert.Contains("... (diff truncated)", SqliteDiff.Files(null, before, "x.db", maxLines: 2).Diff.Text);
        }

        [Fact]
        public void The_window_shows_row_changes_without_line_numbers()
        {
            var rows = UnifiedDiff.Parse("  UPDATE T SET A = 2;\n--- a/x.db\n+++ b/x.db\n@@ table T: Id | A @@\n-1 | 1\n+1 | 2\n", "x.db");
            Assert.Contains(rows, r => r.Kind == DiffLineKind.Hunk && r.Text == "table T: Id | A");
            var changed = rows.Where(r => r.Kind is DiffLineKind.Added or DiffLineKind.Removed).ToList();
            Assert.Equal(new[] { "1 | 1", "1 | 2" }, changed.Select(r => r.Text));
            Assert.All(changed, r => Assert.True(r.OldNumber == "" && r.NewNumber == "" && r.Location is null));
        }

        [Theory]
        [InlineData("shop.db에서 주문이 몇 건인지 알려줘", true)]
        [InlineData("Sqlite파일도 읽어줘", true)]
        [InlineData("DB 파일을 열어서 확인해줘", true)]
        [InlineData("데이터베이스 파일 구조를 설명해 주세요", true)]
        [InlineData("Which tables are in data/app.sqlite3?", true)]
        [InlineData("DbContext를 고쳐 주세요", false)]
        [InlineData("DB 연결 코드를 찾아줘", false)]
        [InlineData("explain database filtering", false)]
        public void A_request_about_a_database_file_is_recognized(string request, bool expected) => Assert.Equal(expected, RuleClassifier.NamesDatabase(request));

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_sql_tools_come_with_a_database_and_stay_for_the_conversation(bool router)
        {
            using var repo = new TempRepo();
            Create(repo, "state.bin");
            var llm = new ScriptedLlm()
                .ThenAnswer("ok")
                .ThenCall("read", new { path = "state.bin" }).ThenAnswer("2 tables")
                .ThenAnswer("ok");
            var (agent, _) = Agent(repo, llm, router);
            string Sent(int i) => string.Join(" ", llm.Requests[i].Tools.Select(t => t.Name));

            await agent.RunAsync("explain the settings", NullAgentObserver.Instance, CancellationToken.None);
            Assert.DoesNotContain("sqlite", Sent(0));
            await agent.RunAsync("what is in state.bin?", NullAgentObserver.Instance, CancellationToken.None);
            Assert.DoesNotContain("sqlite", Sent(1));
            Assert.Contains("sqlite_query sqlite_execute", Sent(2));
            Assert.Contains("You can now also use: sqlite_query, sqlite_execute.", llm.Requests[2].Messages.Last().Content);
            await agent.RunAsync("고객별 합계도 보여 주세요", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains("sqlite_query sqlite_execute", Sent(3));
        }

        [Fact]
        public async Task Plan_mode_only_reads_and_an_attached_database_brings_the_tools()
        {
            using var repo = new TempRepo();
            Create(repo);
            var llm = new ScriptedLlm().ThenAnswer("ok");
            var (agent, _) = Agent(repo, llm);
            agent.Session.Mode = AgentMode.Plan;
            await agent.RunAsync("@shop.db 설명해 주세요", NullAgentObserver.Instance, CancellationToken.None);
            var names = llm.Requests[0].Tools.Select(t => t.Name).ToList();
            Assert.Contains("sqlite_query", names);
            Assert.DoesNotContain("sqlite_execute", names);
            Assert.Contains(llm.Requests[0].Messages, m => m.Content.Contains("CREATE TABLE Orders"));
        }
    }
}
