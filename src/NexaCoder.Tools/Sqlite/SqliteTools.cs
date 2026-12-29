using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Files.Sqlite;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.Sqlite
{
    /// <summary>SELECT and other SQL that only reads. The file is opened so that nothing in it can change.</summary>
    public sealed class SqliteQueryTool : ITool
    {
        internal const string ToolName = "sqlite_query";

        public string Name => ToolName;

        public string Description => "Run SELECT on a SQLite database file (.db, .sqlite). Read the file first: read shows its tables.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("Database file."), true),
            ("sql", Schema.String("SQL that only reads."), true));

        public string Summarize(ToolArgs args) => $"sqlite_query {args.GetString("path")}: {Script.OneLine(args.GetString("sql"))}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var full = context.ResolvePath(args.RequireString("path"));
            var display = context.Display(full);
            var sql = args.RequireString("sql");
            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist.{ToolHelpers.SuggestSimilar(full, context)}");
            var denied = await context.AuthorizeAsync("read", full, $"Read {display}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (!SqliteFile.CanOpen(full)) return ToolResult.Error($"{display} {DatabaseText.NotADatabase}.");
            return await Task.Run(() => Run(full, display, sql, context.Limits, cancellationToken), cancellationToken);
        }

        internal static ToolResult Run(string full, string display, string sql, ToolLimits limits, CancellationToken cancellationToken)
        {
            try
            {
                using var database = SqliteDatabase.OpenForReading(full);
                using var limit = database.Limit(Script.TimeLimit, cancellationToken);
                database.AllowOtherFiles = false;
                try
                {
                    var sb = new StringBuilder();
                    int count = 0;
                    foreach (var statement in database.Statements(sql))
                    {
                        if (!statement.IsReadOnly || statement.Kind is "VACUUM") return ToolResult.Error($"{ToolName} only reads, and {statement.Kind} changes the database: use {SqliteExecuteTool.ToolName}. Nothing was changed.");
                        if (statement.Kind is "ATTACH" or "DETACH") return ToolResult.Error(Script.NoOtherFiles);
                        if (count++ > 0) sb.Append('\n');
                        sb.Append(Script.Rows(statement, limits, Math.Max(1000, limits.ReadMaxBytes - sb.Length)));
                    }

                    return count == 0 ? ToolResult.Error("There is no statement in sql.") : ToolResult.Ok($"{display}: {sb.ToString().TrimEnd()}");
                }
                catch (SqliteException ex)
                {
                    return ToolResult.Error(DatabaseText.Explain(database, sql, ex));
                }
            }
            catch (SqliteException ex)
            {
                return ToolResult.Error($"{display} cannot be read: {ex.Message}.");
            }
        }
    }

    /// <summary>
    /// SQL that changes a database. It runs on a copy in memory first, so that a mistake never reaches the file and the user is
    /// asked about the rows that will change, not about SQL alone. Then it runs on the file as one transaction, after a copy for /undo.
    /// </summary>
    public sealed class SqliteExecuteTool : ITool
    {
        internal const string ToolName = "sqlite_execute";

        /// <summary>A larger database is not tried in memory first: the question then has only the SQL.</summary>
        internal static long MaxTrialBytes { get; set; } = 64L << 20;

        /// <summary>A larger database is not copied for /undo, which the question says.</summary>
        internal static long MaxBackupBytes { get; set; } = 200L << 20;

        const int MaxAgain = 5;
        const int MaxPreviewLines = 200;
        const int MaxResultLines = 30;

        public string Name => ToolName;

        public string Description =>
            "Change a SQLite database file with SQL: INSERT, UPDATE, DELETE, CREATE TABLE, ALTER TABLE. Several statements are one transaction: " +
            "when one fails, nothing changes. A new path creates the database.";

        public bool IsReadOnly => false;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("Database file."), true),
            ("sql", Schema.String("One or more statements, separated by \";\"."), true));

        public string Summarize(ToolArgs args) => $"sqlite_execute {args.GetString("path")}: {Script.OneLine(args.GetString("sql"))}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var full = context.ResolvePath(args.RequireString("path"));
            var display = context.Display(full);
            var sql = args.RequireString("sql");
            if (!PathUtil.IsSafePath(full)) return ToolResult.Error("Unsafe path: links/reparse points and unverifiable paths are blocked.");
            if (context.Previews is not null) return ToolResult.Ok("");
            if (Directory.Exists(full)) return ToolResult.Error($"{display} is a directory.");
            bool exists = File.Exists(full);
            if (exists)
            {
                var unread = await context.AuthorizeAsync("read", full, $"Read {display}", null, cancellationToken);
                if (unread is not null) return ToolResult.Error(unread);
                if (!SqliteFile.CanOpen(full)) return ToolResult.Error($"{display} {DatabaseText.NotADatabase}.");
            }
            else if (!SqliteFile.HasName(full))
            {
                return ToolResult.Error($"{display} does not exist. A new database needs a name that ends in .db or .sqlite.{ToolHelpers.SuggestSimilar(full, context)}");
            }

            long size = exists ? new FileInfo(full).Length : 0;
            var trial = await Task.Run(() => size > MaxTrialBytes ? Trial.Skipped(full, sql, cancellationToken) : Trial.Of(exists ? full : null, display, sql, context.Limits, cancellationToken), cancellationToken);
            if (trial.Error is not null) return ToolResult.Error(trial.Error);
            if (trial.OnlyReads) return exists ? await Task.Run(() => SqliteQueryTool.Run(full, display, sql, context.Limits, cancellationToken), cancellationToken) : ToolResult.Error($"{display} does not exist.");
            if (trial.ChangesNothing) return ToolResult.Ok($"{display} was not changed: {trial.WhyNothing}");

            bool undoable = size <= MaxBackupBytes;
            var preview = new StringBuilder();
            foreach (var line in sql.Replace("\r\n", "\n").Trim().Split('\n')) preview.Append("  ").Append(line).Append('\n');
            if (!undoable) preview.Append($"({display} is too large to keep a copy of, {size >> 20:N0} MB: /undo cannot take this back)\n");
            preview.Append(trial.Changes?.Diff.Text ?? $"(not tried beforehand, as {display} is large: which rows change is not known)\n");
            var title = $"{(exists ? "Change" : "Create")} {display}" + (trial.Changes is { Tables: { Count: > 0 } } changes ? ": " + string.Join("; ", changes.Tables) : "");
            var denied = await context.AuthorizeAsync("edit", full, title, preview.ToString(), cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (File.Exists(full) != exists) return ToolResult.Error($"{display} was {(exists ? "deleted" : "created")} by another program in the meantime. Nothing was changed.");

            return await Task.Run(() => Apply(context, full, display, sql, exists, undoable, trial, cancellationToken), cancellationToken);
        }

        static ToolResult Apply(ToolContext context, string full, string display, string sql, bool exists, bool undoable, Trial trial, CancellationToken cancellationToken)
        {
            int before = context.Backups.Count;
            bool done = false;
            try
            {
                if (!exists)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    context.Backups.SaveObserved(full, null);
                }

                Script.Outcome outcome;
                SqliteChanges? changes = null;
                using (var database = SqliteDatabase.OpenForWriting(full, create: !exists))
                using (database.Limit(Script.TimeLimit, cancellationToken))
                {
                    try
                    {
                        if (trial.Changes is not null) SqliteDiff.Keep(database, null);
                        for (int left = MaxAgain; ; left--)
                        {
                            // What is in the file now is kept beside it, to compare with what the SQL has made of it before that is final.
                            long version = database.Version;
                            if (trial.Changes is not null) SqliteDiff.KeepAgain(database, exists ? full : null);
                            try
                            {
                                outcome = Script.Run(database, sql, context.Limits, new Script.Steps
                                {
                                    Expected = trial.Counts,
                                    Alone = () =>
                                    {
                                        if (database.Version != version) throw new SqliteException(Script.OtherProgram, Script.ChangedBefore);
                                    },

                                    // The copy is made once this change is the only one that can be going on.
                                    BeforeChange = () =>
                                    {
                                        if (exists && undoable) SaveCopy(context, full, display);
                                    },
                                    BeforeCommit = () =>
                                    {
                                        if (trial.Changes is not { } agreed) return;
                                        changes = SqliteDiff.SinceKept(database, display, MaxPreviewLines);
                                        bool varies = Script.Varies(database, sql);
                                        if (!changes.SameRowsAs(agreed, valuesMayDiffer: varies)) throw new SqliteException(varies && database.Version == version ? Script.OtherEachTime : Script.OtherProgram);
                                    },
                                });
                                break;
                            }
                            catch (SqliteException ex) when (ex.Code == Script.ChangedBefore && left > 0)
                            {
                                // Another program was faster. Whether it matters for these rows is seen when they are compared.
                            }
                        }
                    }
                    catch (SqliteException ex)
                    {
                        return ToolResult.Error($"{DatabaseText.Explain(database, sql, ex)} {display} was not changed.");
                    }

                    done = true;
                    if (SqliteFile.UsesLog(full)) TryRun(database, "PRAGMA wal_checkpoint(TRUNCATE)");
                }

                if (exists && !undoable) context.Backups.Touched(full);
                else context.Backups.Written(full);
                return ToolResult.Ok(Report(display, exists, outcome, changes ?? trial.Changes, undoable));
            }
            catch (SqliteException ex)
            {
                return ToolResult.Error($"{display} was not changed: {ex.Message}.");
            }
            finally
            {
                context.Permissions.RecordFileWrite(display, done);
                if (!done)
                {
                    if (!exists && File.Exists(full)) SqliteFile.Delete(full);
                    context.Backups.RemoveAfter(before);
                }
            }
        }

        /// <summary>The copy for /undo, which is worth something only when it has the rows of the database.</summary>
        static void SaveCopy(ToolContext context, string full, string display)
        {
            context.Backups.Save(full);
            var copy = context.Backups.Changes[context.Backups.Count - 1].Backup!;
            AfterCopy?.Invoke(copy);
            if (SqliteFile.Damage(copy) is not null || SqliteDiff.Files(copy, full, display) is { IsComplete: true, IsEmpty: false }) throw new SqliteException("the copy for /undo cannot be read or does not have the same rows; is the disk full, or the database damaged?");
        }

        /// <summary>For tests: what can happen to a copy.</summary>
        internal static Action<string>? AfterCopy { get; set; }

        static string Report(string display, bool exists, Script.Outcome outcome, SqliteChanges? happened, bool undoable)
        {
            var sb = new StringBuilder(exists ? "Changed " : "Created ").Append(display);
            if (happened is { } changes)
            {
                if (changes.Tables.Count > 0) sb.Append(" (").Append(string.Join("; ", changes.Tables)).Append(')');
                sb.Append('.');

                // Without the two lines with the file's name.
                var lines = changes.Diff.Text.TrimEnd('\n').Split('\n').Skip(2).ToList();
                foreach (var line in lines.Take(MaxResultLines)) sb.Append('\n').Append(line);
                if (lines.Count > MaxResultLines) sb.Append($"\n... ({lines.Count - MaxResultLines} more lines)");
            }
            else
            {
                sb.Append($". Rows changed by each statement: {string.Join(", ", outcome.Counts.Select(c => $"{c.Kind} {c.Rows:N0}"))}.");
            }

            if (!undoable) sb.Append("\nThere is no copy of the database from before: it is too large.");
            if (outcome.Shown.Length > 0) sb.Append('\n').Append(outcome.Shown);
            return sb.ToString().TrimEnd();
        }

        static void TryRun(SqliteDatabase database, string sql)
        {
            try
            {
                database.Run(sql);
            }
            catch (SqliteException)
            {
                // Another program reads the log: it is merged later.
            }
        }

        /// <summary>What the SQL does, found out without touching the file.</summary>
        sealed class Trial
        {
            public string? Error { get; private set; }

            public bool OnlyReads { get; private set; }

            /// <summary>Null when it was not tried.</summary>
            public SqliteChanges? Changes { get; private set; }

            public IReadOnlyList<(string Kind, int Rows)>? Counts { get; private set; }

            /// <summary>Settings and VACUUM change the file without changing a row.</summary>
            public bool ChangesNothing => Changes is { IsEmpty: true } && Counts!.All(c => !Script.IsMaintenance(c.Kind));

            public string WhyNothing =>
                Counts!.Any(c => c.Kind is "UPDATE" or "DELETE") && Counts!.All(c => c.Rows == 0) ? "no row matches the condition. Look at the values with sqlite_query."
                : "it is like this already.";

            public static Trial Of(string? file, string display, string sql, ToolLimits limits, CancellationToken cancellationToken)
            {
                try
                {
                    using var began = SqliteDatabase.InMemory();
                    using var database = SqliteDatabase.InMemory();
                    if (file is not null)
                    {
                        using var source = SqliteDatabase.OpenForReading(file);
                        using var copying = source.Limit(Script.TimeLimit, cancellationToken);
                        source.CopyTo(began);
                    }

                    began.CopyTo(database);
                    using var limit = database.Limit(Script.TimeLimit, cancellationToken);
                    Script.Outcome outcome;
                    try
                    {
                        outcome = Script.Run(database, sql, limits);
                    }
                    catch (SqliteException ex)
                    {
                        return new Trial { Error = $"{DatabaseText.Explain(database, sql, ex)} {(file is null ? $"{display} was not created." : "Nothing was changed.")}" };
                    }

                    if (outcome.Counts.Count == 0) return outcome.Any ? new Trial { OnlyReads = true } : new Trial { Error = "There is no statement in sql." };
                    return new Trial { Changes = SqliteDiff.Since(began, database, display, MaxPreviewLines), Counts = outcome.Counts };
                }
                catch (SqliteException ex)
                {
                    return new Trial { Error = $"{display} cannot be read: {ex.Message}." };
                }
            }

            public static Trial Skipped(string file, string sql, CancellationToken cancellationToken)
            {
                try
                {
                    using var database = SqliteDatabase.OpenForReading(file);
                    using var limit = database.Limit(Script.TimeLimit, cancellationToken);
                    return new Trial { OnlyReads = database.Statements(sql).All(s => s.IsReadOnly && !Script.IsMaintenance(s.Kind)) };
                }
                catch (SqliteException)
                {
                    return new Trial(); // a statement may need what one before it makes
                }
            }
        }
    }

    /// <summary>Runs SQL that a model wrote.</summary>
    internal static class Script
    {
        public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

        public const string NoOtherFiles = "ATTACH is not possible: one call works on one database file. Copy the rows with a SELECT here and an INSERT in a call for the other file.";

        /// <summary>What a script did.</summary>
        internal sealed class Outcome
        {
            /// <summary>The statements that can change something, and how many rows each did, with triggers and foreign keys.</summary>
            public List<(string Kind, int Rows)> Counts { get; } = new();

            /// <summary>The rows that statements among them returned.</summary>
            public string Shown { get; set; } = "";

            public bool Any { get; set; }
        }

        /// <summary>These change the file but no row and no table.</summary>
        public static bool IsMaintenance(string kind) => kind is "PRAGMA" or "VACUUM" or "REINDEX" or "ANALYZE";

        public const string OtherProgram = "the database was changed by another program in the meantime, so other rows would change than those that were agreed to. Send the call again";

        public const string OtherEachTime = "a time or a random number in the SQL picks other rows each time it runs, so other rows would change than those that were agreed to. Name the rows by their key";

        /// <summary>The code of an error that is no error of SQLite: the file is another one than the one that was looked at.</summary>
        public const int ChangedBefore = -1;

        static readonly Regex Varying = new(@"\b(?:random|randomblob|current_timestamp|current_time|current_date|julianday|unixepoch|(?:date|time|datetime|strftime)\s*\()", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The SQL, or a default or trigger of a table, writes the time or a random number: other values each time.</summary>
        public static bool Varies(SqliteDatabase database, string sql) =>
            Varying.IsMatch(sql) || database.Rows("SELECT sql FROM main.sqlite_master WHERE type IN ('table', 'trigger') AND sql IS NOT NULL").Any(r => Varying.IsMatch(r[0]!));

        /// <summary>What is done on the way; each may throw, and then everything is taken back.</summary>
        internal sealed class Steps
        {
            /// <summary>What the user agreed to: with other numbers everything is taken back.</summary>
            public IReadOnlyList<(string Kind, int Rows)>? Expected { get; set; }

            /// <summary>Called when no other program can change anything any more; not before a statement that runs outside of a transaction.</summary>
            public Action? Alone { get; set; }

            /// <summary>Called once, when nothing has been changed yet.</summary>
            public Action? BeforeChange { get; set; }

            /// <summary>Called when everything is done, and nobody else sees it yet.</summary>
            public Action? BeforeCommit { get; set; }
        }

        public static Outcome Run(SqliteDatabase database, string sql, ToolLimits limits, Steps? steps = null)
        {
            // What the owner of the tables meant to be kept in order. The programs for .NET do the same.
            database.Run("PRAGMA foreign_keys = ON");
            database.AllowOtherFiles = false;
            var outcome = new Outcome();
            bool inside = false, told = false;
            var shown = new StringBuilder();
            void Tell()
            {
                if (told) return;
                told = true;
                steps?.BeforeChange?.Invoke();
            }

            try
            {
                foreach (var statement in database.Statements(sql))
                {
                    // It is one transaction anyway.
                    if (statement.Kind is "BEGIN" or "COMMIT" or "END") continue;
                    if (statement.Kind is "ROLLBACK") throw new SqliteException("ROLLBACK is not needed: when a statement fails, nothing is kept");
                    if (statement.Kind is "ATTACH" or "DETACH") throw new SqliteException(NoOtherFiles);
                    outcome.Any = true;

                    // These have no effect in a transaction, or are not allowed in one.
                    bool alone = statement.Kind is "PRAGMA" or "VACUUM" && !inside;
                    if (statement.Kind is "VACUUM")
                    {
                        if (inside) throw new SqliteException("VACUUM does not work together with other changes: run it in a call of its own");
                        if (Regex.IsMatch(statement.Sql, @"\bINTO\b", RegexOptions.IgnoreCase)) throw new SqliteException("VACUUM INTO writes another file, which is not possible here");
                        database.AllowOtherFiles = true; // its own temporary one
                    }

                    if (!alone && !inside)
                    {
                        database.Run("BEGIN IMMEDIATE");
                        inside = true;
                        if (!told) steps?.Alone?.Invoke();
                    }

                    bool changes = !statement.IsReadOnly || statement.Kind is "VACUUM";
                    if (changes) Tell();
                    int before = database.TotalChanges;
                    if (statement.Columns.Count > 0) shown.Append(Rows(statement, limits, Math.Max(500, limits.ReadMaxBytes / 2 - shown.Length))).Append('\n');
                    while (statement.Step())
                    {
                    }

                    if (changes) outcome.Counts.Add((statement.Kind, database.TotalChanges - before));
                    database.AllowOtherFiles = false;
                }

                if (steps?.Expected is { } expected && !expected.SequenceEqual(outcome.Counts)) throw new SqliteException(Varies(database, sql) ? OtherEachTime : OtherProgram);

                if (inside)
                {
                    steps?.BeforeCommit?.Invoke();
                    database.Run("COMMIT");
                }

                inside = false;
            }
            finally
            {
                if (inside) TakeBack(database);
            }

            outcome.Shown = shown.ToString().TrimEnd();
            return outcome;
        }

        static void TakeBack(SqliteDatabase database)
        {
            try
            {
                database.Run("ROLLBACK");
            }
            catch (Exception ex) when (ex is SqliteException or OperationCanceledException)
            {
                // The engine has done it, or does when the connection is closed.
            }
        }

        /// <summary>The rows of a statement as a table; stops when there is no room for more.</summary>
        public static string Rows(SqliteStatement statement, ToolLimits limits, int maxChars)
        {
            var body = new StringBuilder();
            int count = 0;
            bool cut = false, more = false;
            while (statement.Step())
            {
                var line = statement.Row(limits.LineMaxChars, ref cut) + "\n";
                if (count >= limits.ReadMaxLines || (count > 0 && body.Length + line.Length > maxChars))
                {
                    more = true;
                    break;
                }

                body.Append(line);
                count++;
            }

            if (statement.Columns.Count == 0) return "done.\n";
            var names = string.Join(" | ", statement.Columns);
            if (count == 0) return $"no rows ({names})\n";
            return $"{(more ? "the first " : "")}{count:N0} row{(count == 1 ? "" : "s")}\n{names}\n{body}" +
                   (more ? "... more rows. Pick, count or sum them in SQL, or go on with LIMIT and OFFSET.\n" : "") +
                   (cut ? "Long texts are cut (\"...\"): substr(column, start, length) shows the rest.\n" : "");
        }

        public static string OneLine(string? sql)
        {
            const int Max = 120;
            var text = string.Join(" ", (sql ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length > Max ? text.Substring(0, Max) + "..." : text;
        }
    }
}
