using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files.Sqlite;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.Sqlite
{
    /// <summary>Shows a SQLite database as the read tool shows a file: its tables, or the rows of one.</summary>
    internal static class DatabaseText
    {
        /// <summary>With more tables than this the first rows of each cost more room than they are worth.</summary>
        const int MaxTablesWithRows = 8;
        const int ExampleRows = 2;
        const int ExampleChars = 40;
        static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

        /// <summary>Counting the rows of a large table reads all of it.</summary>
        static readonly TimeSpan CountLimit = TimeSpan.FromSeconds(2);

        public const string NotADatabase = "is not a SQLite database, or it is encrypted";

        /// <summary>Text in a file of this name would only damage it.</summary>
        public static string CannotWrite(string display) => $"{display} is a SQLite database, which the file tools cannot write. Use sqlite_execute: SQL such as INSERT, UPDATE or CREATE TABLE changes it, or creates the file.";

        /// <param name="table">Null or empty: which tables there are.</param>
        public static ToolResult Read(string full, string display, string? table, int? offset, int? rows, ToolLimits limits, int maxChars, CancellationToken cancellationToken)
        {
            try
            {
                table = (table ?? "").Trim().Trim('"', '\'', '[', ']', '`');
                return table.Length == 0 ? Overview(full, display, maxChars, cancellationToken) : Rows(full, display, table, offset, rows, limits, maxChars, cancellationToken);
            }
            catch (SqliteException ex)
            {
                return ToolResult.Error($"{display} cannot be read: {ex.Message}.");
            }
        }

        static ToolResult Overview(string full, string display, int maxChars, CancellationToken cancellationToken)
        {
            using var database = SqliteDatabase.OpenForReading(full);
            using var limit = database.Limit(TimeLimit, cancellationToken);
            var objects = database.Rows("SELECT type, name, sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite~_%' ESCAPE '~' " +
                                        "ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'view' THEN 1 WHEN 'index' THEN 2 ELSE 3 END, rowid");
            if (objects.Count == 0) return ToolResult.Ok($"{display} (SQLite database: no tables)\nCreate tables with sqlite_execute.");

            var kinds = objects.GroupBy(o => o[0]!).Select(g => $"{g.Count()} {(g.Count() == 1 ? g.Key : g.Key == "index" ? "indexes" : g.Key + "s")}");
            var sb = new StringBuilder($"{display} (SQLite database: {string.Join(", ", kinds)})\n");
            bool examples = objects.Count(o => o[0] == "table") <= MaxTablesWithRows;
            var left = new List<string>();
            foreach (var o in objects)
            {
                var part = new StringBuilder(o[2]!.Replace("\r\n", "\n").Trim()).Append(";\n");
                if (o[0] == "table") part.Append(About(full, o[1]!, examples, cancellationToken)).Append('\n');
                if (left.Count > 0 || sb.Length + part.Length > maxChars) left.Add(o[1]!);
                else sb.Append(part);
            }

            if (left.Count > 0) sb.Append($"... and {left.Count} more: {string.Join(", ", left.Take(100))}{(left.Count > 100 ? ", ..." : "")}. sqlite_query shows one with SELECT sql FROM sqlite_master WHERE name = '...'.\n");
            var first = objects.FirstOrDefault(o => o[0] == "table") ?? objects[0];
            sb.Append($"Read rows with sheet=\"{first[1]}\". SQL: sqlite_query reads, sqlite_execute changes rows and tables.");
            return ToolResult.Ok(sb.ToString());
        }

        /// <summary>How many rows a table has, and the first ones: they show how dates and states are written.</summary>
        static string About(string full, string table, bool examples, CancellationToken cancellationToken)
        {
            try
            {
                using var database = SqliteDatabase.OpenForReading(full);
                using var limit = database.Limit(CountLimit, cancellationToken);
                var quoted = SqliteDatabase.Quote(table);
                string text = "";
                if (examples)
                {
                    foreach (var statement in database.Statements($"SELECT * FROM {quoted} LIMIT {ExampleRows}"))
                    {
                        bool cut = false;
                        while (statement.Step()) text += (text.Length == 0 ? string.Join(" | ", statement.Columns) + "\n" : "") + statement.Row(ExampleChars, ref cut) + "\n";
                    }
                }

                string count;
                try
                {
                    long rows = database.Number($"SELECT count(*) FROM {quoted}");
                    count = $"{rows:N0} row{(rows == 1 ? "" : "s")}";
                }
                catch (SqliteException) when (text.Length > 0)
                {
                    count = "Many rows";
                }

                return "-- " + count + (text.Length > 0 ? ", such as:\n" + text : "\n");
            }
            catch (SqliteException ex)
            {
                return $"-- its rows cannot be read: {ex.Message}\n"; // a virtual table of a module that is not here, for example
            }
        }

        static ToolResult Rows(string full, string display, string table, int? offset, int? rows, ToolLimits limits, int maxChars, CancellationToken cancellationToken)
        {
            using var database = SqliteDatabase.OpenForReading(full);
            using var limit = database.Limit(TimeLimit, cancellationToken);
            var names = Tables(database);
            if (names.FirstOrDefault(n => n.Equals(table, StringComparison.OrdinalIgnoreCase)) is not { } name) return ToolResult.Error($"{display} has no table '{table}'. {List(names)}");

            var quoted = SqliteDatabase.Quote(name);
            long count = database.Number($"SELECT count(*) FROM {quoted}");
            if (count == 0) return ToolResult.Ok($"{display}: table {name} is empty. Its columns: {string.Join(", ", ColumnsOf(database, name))}.");
            int start = Math.Max(1, offset ?? 1);
            if (start > count) return ToolResult.Error($"Row {start} is past the end of table {name} ({count} rows).");
            int max = Math.Max(1, limits.ReadMaxLines);
            if (rows is int r && r > 0) max = Math.Min(max, r);

            var body = new StringBuilder();
            int end = start - 1;
            bool cut = false;
            foreach (var statement in database.Statements($"SELECT * FROM {quoted} LIMIT {max} OFFSET {start - 1}"))
            {
                body.Append("     | ").Append(string.Join(" | ", statement.Columns)).Append('\n');
                while (statement.Step())
                {
                    var line = $"{end + 1,5}| {statement.Row(limits.LineMaxChars, ref cut)}\n";
                    if (body.Length + line.Length > maxChars && end >= start) break;
                    body.Append(line);
                    end++;
                }
            }

            var sb = new StringBuilder($"{display} (rows {start}-{end} of {count}) table {name}\n").Append(body);
            if (end < count) sb.Append($"... more rows. Continue with offset={end + 1}, or pick what you need with sqlite_query.\n");
            if (cut) sb.Append("Long texts are cut (\"...\"). sqlite_query with substr(column, start, length) shows the rest.\n");
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        internal static List<string> Tables(SqliteDatabase database) =>
            database.Rows("SELECT name FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite~_%' ESCAPE '~' ORDER BY rowid").Select(r => r[0]!).ToList();

        static string List(List<string> names) => names.Count == 0 ? "It has no tables." : $"Its tables: {string.Join(", ", names.Take(100))}{(names.Count > 100 ? ", ..." : "")}.";

        static IEnumerable<string> ColumnsOf(SqliteDatabase database, string table) => database.Rows($"PRAGMA table_info({SqliteDatabase.Quote(table)})").Select(r => r[1]!);

        static readonly Regex NoTable = new(@"^no such table: (?:\w+\.)?(?<name>.+)$", RegexOptions.CultureInvariant);
        static readonly Regex NoColumn = new(@"^no such column: |has no column named ", RegexOptions.CultureInvariant);
        static readonly Regex Top = new(@"\bSELECT\s+(?:DISTINCT\s+)?TOP\s*\(?\s*\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>What went wrong with a statement, with the names that there are: a model that guessed one does not have to look them up.</summary>
        public static string Explain(SqliteDatabase database, string sql, SqliteException error)
        {
            var text = "SQL error: " + error.Message.TrimEnd('.') + ".";
            try
            {
                var names = Tables(database);
                if (NoTable.Match(error.Message) is { Success: true } missing)
                {
                    var close = NameSimilarity.Closest(missing.Groups["name"].Value, names, max: 1);
                    return text + (close.Count > 0 ? $" Did you mean {close[0]}?" : "") + " " + List(names);
                }

                if (NoColumn.IsMatch(error.Message))
                {
                    var used = names.Where(n => Regex.IsMatch(sql, $@"(?<!\w){Regex.Escape(n)}(?!\w)", RegexOptions.IgnoreCase)).Take(5).ToList();
                    return text + string.Concat(used.Select(n => $" Columns of {n}: {string.Join(", ", ColumnsOf(database, n))}."));
                }

                if (Top.IsMatch(sql)) return text + " SQLite has no TOP: write LIMIT at the end.";
            }
            catch (SqliteException)
            {
                // The names are a help only.
            }

            return text;
        }
    }
}
