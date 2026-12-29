using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using NexaCoder.Core.Text;

namespace NexaCoder.Core.Files.Sqlite
{
    /// <summary>What is different between two versions of a database: its tables and its rows, not its bytes.</summary>
    public sealed class SqliteChanges
    {
        readonly string _rows, _values;

        internal SqliteChanges(DiffResult diff, IReadOnlyList<string> tables, bool isComplete, string rows, string values)
        {
            Diff = diff;
            Tables = tables;
            IsComplete = isComplete;
            _rows = rows;
            _values = values;
        }

        /// <summary>
        /// The same rows change, by their keys and by what is in them before, and get the same values. All of them count, also those
        /// that the diff has no room for.
        /// </summary>
        /// <param name="valuesMayDiffer">The new values hold the time or a random number, so only the rows have to be the same.</param>
        public bool SameRowsAs(SqliteChanges other, bool valuesMayDiffer = false) =>
            _rows == other._rows && (valuesMayDiffer || _values == other._values) && Tables.SequenceEqual(other.Tables);

        /// <summary>Written like the diff of a text file, with "@@ table Orders: Id | State @@" above the rows of a table.</summary>
        public DiffResult Diff { get; }

        /// <summary>For each table with other rows: "2 rows changed, 1 added in Orders". Then "schema" when tables, indexes or views are different.</summary>
        public IReadOnlyList<string> Tables { get; }

        /// <summary>Everything was compared; else a note in the diff says what was not.</summary>
        public bool IsComplete { get; }

        public bool IsEmpty => IsComplete && Tables.Count == 0;
    }

    public static class SqliteDiff
    {
        const string Before = "nexa_before", After = "nexa_after";

        /// <summary>A row of a table with more columns shows only the columns that changed.</summary>
        const int WholeRowColumns = 8;
        const int MaxCellChars = 80;
        static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(5);

        /// <summary>Compares two files; null for one that is not there.</summary>
        public static SqliteChanges Files(string? before, string? after, string display, int maxLines = 400)
        {
            using var database = SqliteDatabase.InMemory();
            using var limit = database.Limit(TimeLimit, CancellationToken.None);
            database.Attach(before is not null && File.Exists(before) ? before : null, Before);
            database.Attach(after is not null && File.Exists(after) ? after : null, After);
            return new Comparison(database, Before, After, display, maxLines).Run();
        }

        /// <summary>Compares what is in <paramref name="changed"/> now with the database it began as.</summary>
        public static SqliteChanges Since(SqliteDatabase began, SqliteDatabase changed, string display, int maxLines = 400)
        {
            changed.Attach(null, Before);
            began.CopyTo(changed, Before);
            return new Comparison(changed, Before, "main", display, maxLines).Run();
        }

        /// <summary>Gives a connection a copy of the database at <paramref name="file"/> as it is now (null: an empty one), for <see cref="SinceKept"/>.</summary>
        public static void Keep(SqliteDatabase database, string? file)
        {
            database.Attach(null, Before);
            KeepAgain(database, file);
        }

        /// <summary>The same once more, when another program has changed the file since.</summary>
        public static void KeepAgain(SqliteDatabase database, string? file)
        {
            if (file is null) return;
            using var source = SqliteDatabase.OpenForReading(file);
            source.CopyTo(database, Before);
        }

        /// <summary>What this connection has changed since <see cref="Keep"/>, also when it is not committed yet.</summary>
        public static SqliteChanges SinceKept(SqliteDatabase database, string display, int maxLines = 400) => new Comparison(database, Before, "main", display, maxLines).Run();

        sealed class Comparison
        {
            readonly SqliteDatabase _database;
            readonly string _old;
            readonly string _new;
            readonly int _maxLines;
            readonly StringBuilder _text;
            readonly List<string> _tables = new();
            readonly Print _rows = new(), _values = new();
            string? _title;
            int _added, _removed, _lines;
            bool _complete = true;

            public Comparison(SqliteDatabase database, string old, string now, string display, int maxLines)
            {
                _database = database;
                _old = old;
                _new = now;
                _maxLines = maxLines;
                _text = new StringBuilder($"--- a/{display}\n+++ b/{display}\n");
            }

            public SqliteChanges Run()
            {
                bool schema = false;
                try
                {
                    var old = Objects(_old);
                    var now = Objects(_new);
                    schema = Schema(old, now);
                    foreach (var name in RowTables(old).Concat(RowTables(now)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                    {
                        try
                        {
                            Table(name, old.ContainsKey(("table", name.ToUpperInvariant())), now.ContainsKey(("table", name.ToUpperInvariant())));
                        }
                        catch (SqliteException ex) when (ex.Code != SqliteNative.Interrupted)
                        {
                            Skipped($"(the rows of {name} are not compared: {ex.Message})");
                        }
                    }
                }
                catch (SqliteException ex)
                {
                    Skipped($"(not everything is compared: {ex.Message})");
                }

                if (_lines > _maxLines) _text.Append("... (diff truncated)\n");
                if (schema) _tables.Add("schema");
                return new SqliteChanges(new DiffResult(_text.ToString(), _added, _removed, 1, 1), _tables, _complete, _rows.End(), _values.End());
            }

            void Skipped(string note)
            {
                _complete = false;
                _text.Append(note).Append('\n');
                _rows.Writer.Write(note);
            }

            void Line(char sign, string text)
            {
                if (sign == '+') _added++;
                else _removed++;
                if (_lines++ >= _maxLines) return;
                if (_title is not null) _text.Append(_title).Append('\n');
                _title = null;
                _text.Append(sign).Append(text).Append('\n');
            }

            /// <summary>The SQL that made each table, index, view and trigger.</summary>
            Dictionary<(string Type, string Name), (string Name, string Sql)> Objects(string schema) =>
                _database.Rows($"SELECT type, name, sql FROM {schema}.sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite~_%' ESCAPE '~' ORDER BY rowid")
                    .ToDictionary(r => (r[0]!, r[1]!.ToUpperInvariant()), r => (r[1]!, r[2]!));

            bool Schema(Dictionary<(string Type, string Name), (string Name, string Sql)> old, Dictionary<(string Type, string Name), (string Name, string Sql)> now)
            {
                _title = "@@ schema @@";
                bool any = false;
                foreach (var key in old.Keys.Concat(now.Keys.Where(k => !old.ContainsKey(k))))
                {
                    var before = old.TryGetValue(key, out var o) ? o.Sql : null;
                    var after = now.TryGetValue(key, out var n) ? n.Sql : null;
                    if (before == after) continue;
                    any = true;
                    foreach (var line in Lines(before)) Line('-', line);
                    foreach (var line in Lines(after)) Line('+', line);
                    _rows.Writer.Write($"{key.Type} {key.Name}\n{before}\n{after}");
                }

                return any;
            }

            static IEnumerable<string> Lines(string? sql) => sql is null ? Array.Empty<string>() : sql.Replace("\r\n", "\n").Split('\n');

            /// <summary>The tables with rows of their own. A virtual table shows its content through others that are named after it.</summary>
            static IEnumerable<string> RowTables(Dictionary<(string Type, string Name), (string Name, string Sql)> objects)
            {
                bool IsVirtual(string sql) => sql.TrimStart().StartsWith("CREATE VIRTUAL", StringComparison.OrdinalIgnoreCase);
                var tables = objects.Where(o => o.Key.Type == "table").Select(o => o.Value).ToList();
                var virtuals = tables.Where(t => IsVirtual(t.Sql)).Select(t => t.Name + "_").ToList();
                return tables.Where(t => !IsVirtual(t.Sql) && !virtuals.Any(v => t.Name.StartsWith(v, StringComparison.OrdinalIgnoreCase))).Select(t => t.Name);
            }

            /// <summary>The columns that are stored, and those of the primary key in its order.</summary>
            (List<string> All, List<string> Key) Columns(string schema, string table)
            {
                var rows = _database.Rows($"PRAGMA {schema}.table_info({SqliteDatabase.Quote(table)})");
                return (rows.Select(r => r[1]!).ToList(), rows.Where(r => r[5] != "0").OrderBy(r => int.Parse(r[5]!)).Select(r => r[1]!).ToList());
            }

            /// <summary>The name of the row's number, for a table without a primary key; null when it has none or its columns take all three names.</summary>
            string? RowNumber(string schema, string table, List<string> columns)
            {
                var name = new[] { "_rowid_", "rowid", "oid" }.FirstOrDefault(n => !columns.Contains(n, StringComparer.OrdinalIgnoreCase));
                if (name is null) return null;
                try
                {
                    _database.Run($"SELECT {name} FROM {schema}.{SqliteDatabase.Quote(table)} LIMIT 0");
                    return name;
                }
                catch (SqliteException ex) when (ex.Code != SqliteNative.Interrupted)
                {
                    return null;
                }
            }

            void Table(string name, bool wasThere, bool isThere)
            {
                var quoted = SqliteDatabase.Quote(name);
                var old = wasThere ? Columns(_old, name) : (new List<string>(), new List<string>());
                var now = isThere ? Columns(_new, name) : (new List<string>(), new List<string>());
                var columns = !wasThere ? now.Item1 : !isThere ? old.Item1 : old.Item1.Where(c => now.Item1.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                if (columns.Count == 0) return;
                _title = $"@@ table {name}: {string.Join(" | ", columns)} @@";
                _rows.Writer.Write(name);
                string Of(string row) => string.Join(", ", columns.Select(c => row + "." + SqliteDatabase.Quote(c)));

                int changed = 0, added = 0, removed = 0;
                if (!isThere) removed = Whole('-', $"SELECT {Of("o")} FROM {_old}.{quoted} o");
                else if (!wasThere) added = Whole('+', $"SELECT {Of("n")} FROM {_new}.{quoted} n");
                else
                {
                    var key = old.Item2.Count > 0 && old.Item2.SequenceEqual(now.Item2, StringComparer.OrdinalIgnoreCase) ? old.Item2.Select(SqliteDatabase.Quote).ToList()
                        : RowNumber(_old, name, columns) is { } number && RowNumber(_new, name, columns) == number ? new List<string> { number } : null;
                    if (key is null)
                    {
                        removed = Whole('-', $"SELECT {Of("o")} FROM {_old}.{quoted} o EXCEPT SELECT {Of("n")} FROM {_new}.{quoted} n");
                        added = Whole('+', $"SELECT {Of("n")} FROM {_new}.{quoted} n EXCEPT SELECT {Of("o")} FROM {_old}.{quoted} o");
                    }
                    else
                    {
                        var same = string.Join(" AND ", key.Select(k => $"n.{k} = o.{k}"));

                        // Byte for byte: a column that takes "a" for "A" in a search has changed all the same.
                        var different = string.Join(" OR ", columns.Select(c => $"o.{SqliteDatabase.Quote(c)} COLLATE BINARY IS NOT n.{SqliteDatabase.Quote(c)}"));
                        string By(string row) => string.Join(", ", key.Select(k => row + "." + k));
                        changed = Changed(columns, key, $"SELECT {Of("o")}, {Of("n")}, {By("o")} FROM {_old}.{quoted} o JOIN {_new}.{quoted} n ON {same} WHERE {different} ORDER BY {By("o")}");
                        removed = Whole('-', $"SELECT {Of("o")}, {By("o")} FROM {_old}.{quoted} o WHERE NOT EXISTS (SELECT 1 FROM {_new}.{quoted} n WHERE {same}) ORDER BY {By("o")}", key.Count);
                        added = Whole('+', $"SELECT {Of("n")}, {By("n")} FROM {_new}.{quoted} n WHERE NOT EXISTS (SELECT 1 FROM {_old}.{quoted} o WHERE {same}) ORDER BY {By("n")}", key.Count);
                    }
                }

                var parts = new List<string>();
                void Part(int count, string what)
                {
                    if (count > 0) parts.Add(parts.Count == 0 ? $"{count:N0} row{(count == 1 ? "" : "s")} {what}" : $"{count:N0} {what}");
                }

                Part(changed, "changed");
                Part(added, "added");
                Part(removed, "removed");
                if (parts.Count > 0) _tables.Add(string.Join(", ", parts) + " in " + name);
            }

            /// <param name="keys">So many columns at the end are the key: compared, and not shown.</param>
            int Whole(char sign, string query, int keys = 0)
            {
                int count = 0;
                bool cut = false;
                foreach (var statement in _database.Statements(query))
                {
                    int shown = statement.Columns.Count - keys;
                    for (; statement.Step(); count++)
                    {
                        // A row that is gone says which one it was; a new one is a value, and that there is one.
                        _rows.Writer.Write(sign);
                        for (int i = 0; i < statement.Columns.Count; i++) statement.WriteTo((sign == '-' ? _rows : _values).Writer, i);
                        Line(sign, _lines < _maxLines ? statement.Row(MaxCellChars, ref cut, shown) : "");
                    }
                }

                return count;
            }

            int Changed(List<string> columns, List<string> key, string query)
            {
                int count = 0;
                bool cut = false;
                foreach (var statement in _database.Statements(query))
                {
                    for (; statement.Step(); count++)
                    {
                        _rows.Writer.Write('~');
                        for (int i = 0; i < statement.Columns.Count; i++) statement.WriteTo((i >= columns.Count && i < columns.Count * 2 ? _values : _rows).Writer, i);
                        if (_lines >= _maxLines)
                        {
                            Line('-', "");
                            Line('+', "");
                            continue;
                        }

                        var before = Enumerable.Range(0, columns.Count).Select(i => statement.Text(i)).ToList();
                        var after = Enumerable.Range(0, columns.Count).Select(i => statement.Text(i + columns.Count)).ToList();
                        bool whole = columns.Count <= WholeRowColumns;
                        string Show(int from) => string.Join(" | ", Enumerable.Range(0, columns.Count)
                            .Where(i => whole || before[i] != after[i] || key.Contains(SqliteDatabase.Quote(columns[i]), StringComparer.OrdinalIgnoreCase))
                            .Select(i => (whole ? "" : columns[i] + "=") + statement.Show(i + from, MaxCellChars, ref cut)));
                        Line('-', Show(0));
                        Line('+', Show(columns.Count));
                    }
                }

                return count;
            }
        }

        /// <summary>A hash of what is written to it, however much it is.</summary>
        sealed class Print
        {
            readonly SHA256 _hash = SHA256.Create();
            readonly CryptoStream _stream;

            public Print()
            {
                _stream = new CryptoStream(Stream.Null, _hash, CryptoStreamMode.Write);
                Writer = new BinaryWriter(new BufferedStream(_stream, 1 << 14), Encoding.UTF8);
            }

            public BinaryWriter Writer { get; }

            public string End()
            {
                Writer.Flush();
                _stream.FlushFinalBlock();
                var text = Convert.ToBase64String(_hash.Hash);
                Writer.Dispose();
                _hash.Dispose();
                return text;
            }
        }
    }
}
