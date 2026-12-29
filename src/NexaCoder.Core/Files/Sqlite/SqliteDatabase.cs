using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace NexaCoder.Core.Files.Sqlite
{
    /// <summary>What the engine refused. An IOException, so that what can go wrong with a file and with a database is caught alike.</summary>
    public sealed class SqliteException : IOException
    {
        public SqliteException(string message, int code = 0)
            : base(message) => Code = code;

        /// <summary>The engine's result code, or 0 for a refusal of our own.</summary>
        public int Code { get; }

        public bool IsBusy => (Code & 0xFF) is SqliteNative.Busy or SqliteNative.Locked;
    }

    /// <summary>A connection to one SQLite database. Not for several threads at once, but for <see cref="Limit"/>.</summary>
    public sealed class SqliteDatabase : IDisposable
    {
        /// <summary>How long to wait for a program that is writing.</summary>
        internal static int BusyMilliseconds { get; set; } = 5000;

        readonly object _closing = new();
        IntPtr _db;
        CancellationToken _stop;
        CancellationToken _user;
        TimeSpan _time;

        SqliteDatabase(IntPtr db) => _db = db;

        /// <summary>Opens a file that is there, without being able to change it. Leaves no files beside it.</summary>
        public static SqliteDatabase OpenForReading(string path) => Open(ReadUri(path), SqliteNative.OpenReadOnly | SqliteNative.OpenUri);

        public static SqliteDatabase OpenForWriting(string path, bool create = false) =>
            Open(path, SqliteNative.OpenReadWrite | (create ? SqliteNative.OpenCreate : 0));

        public static SqliteDatabase InMemory() => Open(":memory:", SqliteNative.OpenReadWrite | SqliteNative.OpenCreate | SqliteNative.OpenUri);

        /// <summary>
        /// The file's address for reading. A database in WAL mode is read through two more files, which a reader that may not
        /// write leaves behind. Without a log everything is in the file itself, and it can be read as it is.
        /// </summary>
        internal static string ReadUri(string path)
        {
            var full = PathUtil.ToSlash(PathUtil.Normalize(path)).Replace("%", "%25").Replace("?", "%3f").Replace("#", "%23");
            bool asItIs = SqliteFile.UsesLog(path) && !SqliteFile.HasLog(path);
            return "file:" + (full.StartsWith("//", StringComparison.Ordinal) ? "//" : "///") + full + "?mode=ro" + (asItIs ? "&immutable=1" : "");
        }

        static SqliteDatabase Open(string name, int flags)
        {
            IntPtr db;
            int code;
            try
            {
                code = SqliteNative.sqlite3_open_v2(Utf8(name), out db, flags, IntPtr.Zero);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                throw new SqliteException("SQLite files need winsqlite3.dll, a part of Windows 10, Windows Server 2016 and newer, which this Windows does not have.");
            }

            var opened = new SqliteDatabase(db);
            if (code != SqliteNative.Ok)
            {
                var error = db == IntPtr.Zero ? new SqliteException("SQLite cannot open the file.", code) : opened.Error(code);
                opened.Dispose();
                throw error;
            }

            SqliteNative.sqlite3_busy_timeout(db, BusyMilliseconds);

            // The file may come from anywhere: SQL in it cannot damage the file format, and its views and triggers get no functions with side effects.
            SqliteNative.sqlite3_db_config(db, SqliteNative.ConfigDefensive, 1, out _);
            SqliteNative.sqlite3_db_config(db, SqliteNative.ConfigTrustedSchema, 0, out _);
            return opened;
        }

        /// <summary>
        /// Off: ATTACH is refused, and with it reading or writing any other file, for SQL that someone else wrote. No statement
        /// but ATTACH and VACUUM opens a file.
        /// </summary>
        public bool AllowOtherFiles
        {
            set => SqliteNative.sqlite3_limit(_db, SqliteNative.LimitAttached, value ? 10 : 0);
        }

        /// <summary>Stops what runs after this time, or when the user cancels. Dispose the result before the connection.</summary>
        public IDisposable Limit(TimeSpan time, CancellationToken user)
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(user);
            _stop = source.Token;
            _user = user;
            _time = time;
            var registration = _stop.Register(Interrupt);
            source.CancelAfter(time);
            return new Ending(() =>
            {
                registration.Dispose();
                source.Dispose();
                _stop = _user = CancellationToken.None;
            });
        }

        sealed class Ending : IDisposable
        {
            readonly Action _end;
            public Ending(Action end) => _end = end;
            public void Dispose() => _end();
        }

        void Interrupt()
        {
            lock (_closing) if (_db != IntPtr.Zero) SqliteNative.sqlite3_interrupt(_db);
        }

        /// <summary>
        /// The statements of a script, one after the other: each is only read when the one before has run, as it may need a table
        /// that one created. A statement does nothing until <see cref="SqliteStatement.Step"/>.
        /// </summary>
        public IEnumerable<SqliteStatement> Statements(string sql)
        {
            var text = GCHandle.Alloc(sql + "\0", GCHandleType.Pinned);
            try
            {
                var start = text.AddrOfPinnedObject();
                for (int at = 0; at < sql.Length;)
                {
                    CheckStop();
                    int code = SqliteNative.sqlite3_prepare16_v2(_db, start + at * 2, (sql.Length - at) * 2, out var handle, out var tail);
                    if (code != SqliteNative.Ok) throw Error(code);
                    int end = (int)((tail.ToInt64() - start.ToInt64()) / 2);
                    if (handle != IntPtr.Zero)
                    {
                        using var statement = new SqliteStatement(this, handle, sql.Substring(at, end - at).Trim());
                        yield return statement;
                    }

                    if (end <= at) yield break;
                    at = end;
                }
            }
            finally
            {
                text.Free();
            }
        }

        /// <summary>Runs SQL of our own.</summary>
        public void Run(string sql)
        {
            foreach (var statement in Statements(sql))
            {
                while (statement.Step())
                {
                }
            }
        }

        public long Number(string sql)
        {
            foreach (var statement in Statements(sql)) return statement.Step() ? statement.Number(0) : 0;
            return 0;
        }

        /// <summary>All rows of a query of our own, each column as text; null for NULL.</summary>
        public List<string?[]> Rows(string sql)
        {
            var rows = new List<string?[]>();
            foreach (var statement in Statements(sql))
            {
                while (statement.Step()) rows.Add(Enumerable.Range(0, statement.Columns.Count).Select(statement.Text).ToArray());
            }

            return rows;
        }

        /// <summary>Rows changed so far on this connection, also those that triggers and foreign keys changed.</summary>
        public int TotalChanges => SqliteNative.sqlite3_total_changes(_db);

        internal int Changes => SqliteNative.sqlite3_changes(_db);

        /// <summary>Copies all of this database over one of another connection ("main", or the name it is attached as).</summary>
        public void CopyTo(SqliteDatabase destination, string name = "main")
        {
            var backup = SqliteNative.sqlite3_backup_init(destination._db, Utf8(name), _db, Utf8("main"));
            if (backup == IntPtr.Zero) throw destination.Error(1);
            var until = DateTime.UtcNow.AddMilliseconds(BusyMilliseconds);
            int code;
            while ((code = SqliteNative.sqlite3_backup_step(backup, 1000)) is SqliteNative.Ok or SqliteNative.Busy or SqliteNative.Locked)
            {
                if (_stop.IsCancellationRequested) break;
                if (code == SqliteNative.Ok) continue;
                if (DateTime.UtcNow > until) break;
                Thread.Sleep(50);
            }

            int finished = SqliteNative.sqlite3_backup_finish(backup);
            CheckStop();
            if (code != SqliteNative.Done) throw finished != SqliteNative.Ok ? destination.Error(finished) : new SqliteException(InUse, code);
        }

        /// <summary>Adds a second database under a name: the file at <paramref name="path"/>, only to be read, or an empty one.</summary>
        internal void Attach(string? path, string name)
        {
            AllowOtherFiles = true;
            Run($"ATTACH '{(path is null ? ":memory:" : ReadUri(path)).Replace("'", "''")}' AS {name}");
        }

        /// <summary>Another number than before says that another connection has changed the database in the meantime.</summary>
        public long Version => Number("PRAGMA main.data_version");

        /// <summary>A name as SQL takes it, whatever is in it.</summary>
        public static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

        const string InUse = "another program is using the database; try again when it has finished, or close it";

        internal void CheckStop()
        {
            if (!_stop.IsCancellationRequested) return;
            _user.ThrowIfCancellationRequested();
            throw new SqliteException($"stopped after {_time.TotalSeconds:0.#} seconds", SqliteNative.Interrupted);
        }

        internal SqliteException Error(int code)
        {
            CheckStop();
            var message = Marshal.PtrToStringUni(SqliteNative.sqlite3_errmsg16(_db)) ?? "unknown error";
            return new SqliteException((code & 0xFF) is SqliteNative.Busy or SqliteNative.Locked ? InUse : message, code);
        }

        static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

        public void Dispose()
        {
            lock (_closing)
            {
                if (_db == IntPtr.Zero) return;
                SqliteNative.sqlite3_close_v2(_db);
                _db = IntPtr.Zero;
            }
        }
    }

    /// <summary>One statement of a script, and the row it is at.</summary>
    public sealed class SqliteStatement : IDisposable
    {
        const int ShownBytes = 16;
        readonly SqliteDatabase _database;
        IntPtr _statement;

        internal SqliteStatement(SqliteDatabase database, IntPtr statement, string text)
        {
            _database = database;
            _statement = statement;
            Sql = text;
            Kind = FirstWord(text);
            IsReadOnly = SqliteNative.sqlite3_stmt_readonly(statement) != 0;
            Columns = Enumerable.Range(0, SqliteNative.sqlite3_column_count(statement))
                .Select(i => Marshal.PtrToStringUni(SqliteNative.sqlite3_column_name16(statement, i)) ?? "").ToList();
        }

        public string Sql { get; }

        /// <summary>Its first word in capitals: "SELECT", "UPDATE".</summary>
        public string Kind { get; }

        /// <summary>It cannot change the database.</summary>
        public bool IsReadOnly { get; }

        public IReadOnlyList<string> Columns { get; }

        /// <summary>Goes to the next row; false when there is none, and then it is done.</summary>
        public bool Step()
        {
            _database.CheckStop();
            int code = SqliteNative.sqlite3_step(_statement);
            return code == SqliteNative.Row ? true : code == SqliteNative.Done ? false : throw _database.Error(code);
        }

        public long Number(int column) => SqliteNative.sqlite3_column_int64(_statement, column);

        public string? Text(int column)
        {
            switch (SqliteNative.sqlite3_column_type(_statement, column))
            {
                case SqliteNative.Null:
                    return null;
                case SqliteNative.Float:
                    double number = SqliteNative.sqlite3_column_double(_statement, column);
                    var text = number.ToString("R", CultureInfo.InvariantCulture);
                    return text.All(c => char.IsDigit(c) || c == '-') ? text + ".0" : text;
                default:
                    var start = SqliteNative.sqlite3_column_text16(_statement, column);
                    return start == IntPtr.Zero ? "" : Marshal.PtrToStringUni(start, SqliteNative.sqlite3_column_bytes16(_statement, column) / 2);
            }
        }

        /// <summary>The value on one line, for a table with "|" between the columns; <paramref name="cut"/> is set when it was longer.</summary>
        public string Show(int column, int maxChars, ref bool cut)
        {
            if (SqliteNative.sqlite3_column_type(_statement, column) == SqliteNative.Blob)
            {
                int length = SqliteNative.sqlite3_column_bytes(_statement, column);
                var bytes = new byte[Math.Min(length, ShownBytes)];
                if (bytes.Length > 0) Marshal.Copy(SqliteNative.sqlite3_column_blob(_statement, column), bytes, 0, bytes.Length);
                return "x'" + BitConverter.ToString(bytes).Replace("-", "") + (length > ShownBytes ? $"...' ({length:N0} bytes)" : "'");
            }

            var text = Text(column);
            if (text is null) return "NULL";
            if (text.Length == 0) return "''";
            if (text == "NULL") return "'NULL'";
            if (text.Length > maxChars)
            {
                text = text.Substring(0, maxChars) + "...";
                cut = true;
            }

            return text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("|", "\\|").Replace("\n", "\\n");
        }

        /// <summary>Everything a value is, type and bytes, for comparing. Before <see cref="Text"/> and <see cref="Show"/>, which may convert it.</summary>
        internal void WriteTo(BinaryWriter writer, int column)
        {
            int type = SqliteNative.sqlite3_column_type(_statement, column);
            writer.Write((byte)type);
            if (type == SqliteNative.Null) return;
            if (type == SqliteNative.Float)
            {
                writer.Write(SqliteNative.sqlite3_column_double(_statement, column));
                return;
            }

            if (type == SqliteNative.Blob)
            {
                var bytes = new byte[SqliteNative.sqlite3_column_bytes(_statement, column)];
                if (bytes.Length > 0) Marshal.Copy(SqliteNative.sqlite3_column_blob(_statement, column), bytes, 0, bytes.Length);
                writer.Write(bytes.Length);
                writer.Write(bytes);
                return;
            }

            writer.Write(Text(column) ?? "");
        }

        public string Row(int maxChars, ref bool cut, int? columns = null)
        {
            var cells = new string[columns ?? Columns.Count];
            for (int i = 0; i < cells.Length; i++) cells[i] = Show(i, maxChars, ref cut);
            return string.Join(" | ", cells);
        }

        /// <summary>The first word after comments and brackets.</summary>
        static string FirstWord(string sql)
        {
            int at = 0;
            while (at < sql.Length)
            {
                if (string.CompareOrdinal(sql, at, "--", 0, 2) == 0) at = After(sql, "\n", at);
                else if (string.CompareOrdinal(sql, at, "/*", 0, 2) == 0) at = After(sql, "*/", at + 2);
                else if (char.IsLetter(sql[at])) break;
                else at++;
            }

            int end = at;
            while (end < sql.Length && char.IsLetter(sql[end])) end++;
            return sql.Substring(at, end - at).ToUpperInvariant();
        }

        static int After(string text, string mark, int from)
        {
            int found = text.IndexOf(mark, from, StringComparison.Ordinal);
            return found < 0 ? text.Length : found + mark.Length;
        }

        public void Dispose()
        {
            if (_statement == IntPtr.Zero) return;
            SqliteNative.sqlite3_finalize(_statement);
            _statement = IntPtr.Zero;
        }
    }
}
