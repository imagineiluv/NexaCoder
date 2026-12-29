using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NexaCoder.Core.Files.Sqlite;

namespace NexaCoder.Core.Files
{
    /// <summary>Remembers what the agent has read, so it cannot overwrite a file it has not seen or that changed since.</summary>
    public sealed class FileTracker
    {
        readonly ConcurrentDictionary<string, string> _seen = new(PathUtil.Comparer);
        readonly ConcurrentDictionary<string, bool> _shown = new(PathUtil.Comparer);

        public void Record(string fullPath)
        {
            if (!PathUtil.IsSafePath(fullPath)) { Forget(fullPath); return; }
            var hash = BackupStore.Hash(fullPath);
            if (hash is not null && hash != BackupStore.Unreadable) _seen[fullPath] = hash;
            else Forget(fullPath);
        }

        /// <summary>The exact bytes returned by read, not a second read which may already be different.</summary>
        public void Record(string fullPath, byte[] observedBytes) => _seen[fullPath] = BackupStore.HashBytes(observedBytes);

        public void RecordHash(string fullPath, string hash) => _seen[fullPath] = hash;

        public string? RecordedHash(string fullPath) => _seen.TryGetValue(fullPath, out var hash) ? hash : null;

        /// <summary>Requires a new read before the next edit (after /undo or /redo changed the file).</summary>
        public void Forget(string fullPath)
        {
            _seen.TryRemove(fullPath, out _);
            _shown.TryRemove(fullPath, out _);
        }

        public bool HasRead(string fullPath) => _seen.ContainsKey(fullPath);

        /// <summary>The text of the file is in the conversation now, or a part of it.</summary>
        public void Shown(string fullPath) => _shown[fullPath] = true;

        public bool IsShown(string fullPath) => _shown.ContainsKey(fullPath);

        /// <summary>After a summary or the removal of old output: the text of the other files is not in the conversation any more.</summary>
        public void KeepShown(Func<string, bool> stillThere)
        {
            foreach (var path in _shown.Keys.Where(p => !stillThere(p)).ToList()) _shown.TryRemove(path, out _);
        }

        /// <summary>The files read or written so far, by their full paths.</summary>
        public ICollection<string> Seen => _seen.Keys;

        /// <summary>Returns an error message, or null when the file may be modified.</summary>
        public string? CheckBeforeWrite(string fullPath, string displayPath)
        {
            if (!PathUtil.IsSafePath(fullPath)) return $"Unsafe path: {displayPath} uses a link or cannot be validated.";
            var current = BackupStore.Hash(fullPath);
            if (!_seen.TryGetValue(fullPath, out var seen))
                return current is null ? null : $"Read {displayPath} before modifying it.";
            if (current != seen || current == BackupStore.Unreadable)
                return $"{displayPath} changed on disk since you last read it. Read it again before modifying it.";
            return null;
        }
    }

    /// <summary>One change the agent made to a file.</summary>
    public sealed class FileChange
    {
        public FileChange(int turn, string target, string? backup, string? afterHash = null)
        {
            Turn = turn;
            Target = target;
            Backup = backup;
            AfterHash = afterHash;
        }

        /// <summary>The request (turn of the session) in which the change was made.</summary>
        public int Turn { get; }

        public string Target { get; }

        /// <summary>A copy of the file from before the change, or null when the agent created the file.</summary>
        public string? Backup { get; }

        /// <summary>The hash of what the agent wrote, to notice later changes by someone else (null when unknown).</summary>
        public string? AfterHash { get; set; }

        /// <summary>Its place among the changes of the session, kept when it is undone and put back.</summary>
        internal int Order { get; set; }
    }

    /// <summary>
    /// Copies files before the agent changes them, so each request can be undone as a whole, and keeps a journal of
    /// every change so the agent can tell which files changed since a given point (for example since the last build).
    /// </summary>
    public sealed class BackupStore
    {
        readonly string _directory;
        readonly List<FileChange> _changes = new();
        readonly List<(int Version, string Path)> _journal = new();
        int _sequence;
        int _order;

        public BackupStore(string directory)
        {
            _directory = directory;

            // A resumed session uses the same folder: never overwrite the copies its changes point to.
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    var name = Path.GetFileName(file);
                    int underscore = name.IndexOf('_');
                    if (underscore > 0 && int.TryParse(name.Substring(0, underscore), out var n)) _sequence = Math.Max(_sequence, n);
                }
            }
        }

        /// <summary>The turn that changes are recorded under; the agent sets it when a request starts.</summary>
        public int CurrentTurn { get; set; }

        /// <summary>Changes that can be undone, oldest first.</summary>
        public IReadOnlyList<FileChange> Changes => _changes;

        public int Count => _changes.Count;

        /// <summary>Increases with every change, including undo and redo.</summary>
        public int Version { get; private set; }

        /// <summary>Files changed (or restored by undo) after the given version, without duplicates.</summary>
        public IReadOnlyList<string> ChangedSince(int version)
        {
            var seen = new HashSet<string>(PathUtil.Comparer);
            var result = new List<string>();
            foreach (var (v, path) in _journal)
            {
                if (v > version && seen.Add(path)) result.Add(path);
            }

            return result;
        }

        /// <summary>Call before the agent writes a file: keeps a copy of the current content.</summary>
        public void Save(string fullPath)
        {
            string? backup = null;
            if (File.Exists(fullPath)) backup = Copy(fullPath, Path.GetFileName(fullPath));
            _changes.Add(new FileChange(CurrentTurn, fullPath, backup) { Order = ++_order });
            Touched(fullPath);
        }

        /// <summary>Journal the exact bytes verified under the writer's open handle, rather than copying a possibly changed path.</summary>
        public void SaveObserved(string fullPath, byte[]? original)
        {
            string? backup = null;
            if (original is not null)
            {
                Directory.CreateDirectory(_directory);
                backup = Path.Combine(_directory, $"{++_sequence:D4}_{Path.GetFileName(fullPath)}");
                File.WriteAllBytes(backup, original);
            }
            _changes.Add(new FileChange(CurrentTurn, fullPath, backup) { Order = ++_order });
            Touched(fullPath);
        }

        /// <summary>Call after the agent wrote a file: remembers what it wrote.</summary>
        public void Written(string fullPath) => Written(fullPath, Hash(fullPath));

        public void Written(string fullPath, string? hash)
        {
            for (int i = _changes.Count - 1; i >= 0; i--)
            {
                if (!PathUtil.Comparer.Equals(_changes[i].Target, fullPath)) continue;
                _changes[i].AfterHash = hash;
                return;
            }
        }

        /// <summary>Records that a file changed without a new undo entry (undo and redo themselves).</summary>
        public void Touched(string fullPath) => _journal.Add((++Version, fullPath));

        /// <summary>Copies a file into the backup folder and returns the copy's path.</summary>
        public string Copy(string fullPath, string name)
        {
            Directory.CreateDirectory(_directory);
            var copy = Path.Combine(_directory, $"{++_sequence:D4}_{name}");
            if (SqliteFile.IsDatabase(fullPath)) SqliteFile.Copy(fullPath, copy);
            else File.Copy(fullPath, copy, overwrite: true);
            return copy;
        }

        /// <summary>Makes a file what it was: the content of a copy, or gone when there was none (null).</summary>
        public static void PutBack(string fullPath, string? copy)
        {
            if (copy is null)
            {
                if (SqliteFile.IsDatabase(fullPath)) SqliteFile.Delete(fullPath);
                else if (File.Exists(fullPath)) File.Delete(fullPath);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            if (SqliteFile.IsDatabase(copy)) SqliteFile.Restore(copy, fullPath);
            else File.Copy(copy, fullPath, overwrite: true);
        }

        /// <summary>Forgets the changes after the first <paramref name="count"/>; the caller has put the files back.</summary>
        public void RemoveAfter(int count) => _changes.RemoveRange(count, _changes.Count - count);

        /// <summary>Removes and returns the changes made in a turn, oldest first.</summary>
        public IReadOnlyList<FileChange> RemoveTurn(int turn)
        {
            var removed = _changes.Where(c => c.Turn == turn).ToList();
            _changes.RemoveAll(c => c.Turn == turn);
            return removed;
        }

        /// <summary>Removes and returns every change of these files, oldest first.</summary>
        public IReadOnlyList<FileChange> RemoveFiles(ISet<string> targets)
        {
            var removed = _changes.Where(c => targets.Contains(c.Target)).ToList();
            _changes.RemoveAll(c => targets.Contains(c.Target));
            return removed;
        }

        /// <summary>Adds changes back (redo, or a resumed session). Changes whose copy is gone are skipped.</summary>
        public int Restore(IEnumerable<FileChange> changes)
        {
            int restored = 0;
            foreach (var change in changes)
            {
                if (change.Backup is not null && !File.Exists(change.Backup)) continue;
                if (change.Order == 0) change.Order = ++_order;
                _changes.Add(change);
                restored++;
            }

            // In the order they were made: within a turn, the first change of a file holds its content from before the turn.
            var ordered = _changes.OrderBy(c => c.Turn).ThenBy(c => c.Order).ToList();
            _changes.Clear();
            _changes.AddRange(ordered);
            return restored;
        }

        /// <summary>What <see cref="Hash"/> returns for a file that exists but cannot be read (locked by another program).</summary>
        public const string Unreadable = "unreadable";

        /// <summary>SHA-256 of the file's bytes, null when it does not exist, or <see cref="Unreadable"/>.</summary>
        public static string? Hash(string fullPath)
        {
            if (!File.Exists(fullPath)) return null;
            try
            {
                using var sha = SHA256.Create();
                using var stream = File.OpenRead(fullPath);
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Unreadable;
            }
        }

        public static string HashBytes(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        /// <summary>True when the file is known to differ from the given hash; false when it matches or cannot be read.</summary>
        public static bool Differs(string fullPath, string? expected)
        {
            var now = Hash(fullPath);
            return now != Unreadable && expected != Unreadable && now != expected;
        }
    }

    /// <summary>The per-repository .nexacoder folder (sessions, backups). It ignores itself in git.</summary>
    public static class StateDirectory
    {
        public const string Name = ".nexacoder";

        public static string Ensure(string root)
        {
            var dir = Path.Combine(root, Name);
            Directory.CreateDirectory(dir);
            var ignore = Path.Combine(dir, ".gitignore");
            if (!File.Exists(ignore)) File.WriteAllText(ignore, "*\n");
            return dir;
        }
    }
}
