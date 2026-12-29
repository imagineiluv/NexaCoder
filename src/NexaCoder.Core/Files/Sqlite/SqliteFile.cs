using System;
using System.IO;
using System.Linq;
using System.Text;

namespace NexaCoder.Core.Files.Sqlite
{
    /// <summary>SQLite databases as files: which ones are, and copies that are right while another program uses the database.</summary>
    public static class SqliteFile
    {
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("SQLite format 3\0");
        static readonly string[] Extensions = { ".db", ".db3", ".sqlite", ".sqlite3", ".s3db", ".sl3" };

        /// <summary>By its first bytes, whatever its name.</summary>
        public static bool IsDatabase(string path) => Header(path) is { } header && header.Take(Magic.Length).SequenceEqual(Magic);

        /// <summary>A name that such files have.</summary>
        public static bool HasName(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        /// <summary>A database, or the empty file that is one without any tables.</summary>
        public static bool CanOpen(string path) => IsDatabase(path) || (HasName(path) && File.Exists(path) && new FileInfo(path).Length == 0);

        /// <summary>It is in WAL mode: changes go to a log beside it first.</summary>
        public static bool UsesLog(string path) => Header(path) is { } header && header[18] == 2;

        internal static bool HasLog(string path) => HasContent(path + "-wal");

        static bool HasContent(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

        static byte[]? Header(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var header = new byte[20];
                int read = 0;
                while (read < header.Length && stream.Read(header, read, header.Length - read) is > 0 and var more) read += more;
                return read == header.Length ? header : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Copies a database as it is at one moment, with what is still in its log.</summary>
        public static void Copy(string source, string copy)
        {
            using var database = SqliteDatabase.OpenForReading(source);

            // While it is being read, nobody can finish a change.
            database.Run("BEGIN");
            database.Number("SELECT count(*) FROM sqlite_master");
            if (HasLog(source))
            {
                File.Delete(copy);
                using var destination = SqliteDatabase.OpenForWriting(copy, create: true);
                database.CopyTo(destination);
            }
            else
            {
                using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = new FileStream(copy, FileMode.Create, FileAccess.Write);
                from.CopyTo(to);
            }

            database.Run("COMMIT");
        }

        /// <summary>
        /// Puts a copy back. When no other program has the database open, the file gets the very bytes of the copy; otherwise
        /// the engine writes the content as one change, which the other program then sees.
        /// </summary>
        public static void Restore(string copy, string target)
        {
            if (Damage(copy) is { } damage) throw new SqliteException($"the copy of it is damaged ({damage}). The database was left as it is.");
            if (!HasLog(target) && !HasContent(target + "-journal"))
            {
                try
                {
                    using var to = new FileStream(target, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    using var from = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read);
                    from.CopyTo(to);
                    to.SetLength(to.Position);
                    return;
                }
                catch (IOException) when (IsDatabase(target))
                {
                    // It is open somewhere.
                }
            }

            using var source = SqliteDatabase.OpenForReading(copy);
            using var destination = SqliteDatabase.OpenForWriting(target, create: true);
            source.CopyTo(destination);
        }

        /// <summary>What is wrong with the file itself, null when it can be read; not whether its rows keep the rules of their tables.</summary>
        public static string? Damage(string path)
        {
            try
            {
                using var database = SqliteDatabase.OpenForReading(path);
                var found = database.Rows("PRAGMA quick_check(1)").Select(r => r[0] ?? "").FirstOrDefault() ?? "";
                return found.StartsWith("***", StringComparison.Ordinal) ? found.Split('\n').Last().Trim() : null;
            }
            catch (SqliteException ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Deletes a database with the files that belong to it.</summary>
        public static void Delete(string path)
        {
            File.Delete(path);
            foreach (var end in new[] { "-wal", "-shm", "-journal" }) File.Delete(path + end);
        }
    }
}
