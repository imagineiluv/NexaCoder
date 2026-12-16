using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NexaCoder.Core.Files
{
    /// <summary>Remembers what the agent has read, so it cannot overwrite a file it has not seen or that changed since.</summary>
    public sealed class FileTracker
    {
        readonly ConcurrentDictionary<string, (DateTime WriteTime, long Length)> _seen = new(PathUtil.Comparer);

        public void Record(string fullPath)
        {
            var info = new FileInfo(fullPath);
            if (info.Exists) _seen[fullPath] = (info.LastWriteTimeUtc, info.Length);
        }

        public bool HasRead(string fullPath) => _seen.ContainsKey(fullPath);

        /// <summary>Returns an error message, or null when the file may be modified.</summary>
        public string? CheckBeforeWrite(string fullPath, string displayPath)
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists) return null;
            if (!_seen.TryGetValue(fullPath, out var seen)) return $"Read {displayPath} before modifying it.";
            if (seen.WriteTime != info.LastWriteTimeUtc || seen.Length != info.Length)
            {
                return $"{displayPath} changed on disk since you last read it. Read it again before modifying it.";
            }

            return null;
        }
    }

    /// <summary>
    /// Copies files before they are modified so changes can be undone (most recent first), and keeps a journal of
    /// every change so the agent can tell which files changed since a given point (for example since the last build).
    /// </summary>
    public sealed class BackupStore
    {
        readonly string _directory;
        readonly Stack<(string Target, string? Backup)> _entries = new();
        readonly List<(int Version, string Path)> _journal = new();
        int _sequence;

        public BackupStore(string directory)
        {
            _directory = directory;

            // A resumed session uses the same folder: never overwrite the copies its undo entries point to.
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

        public int Count => _entries.Count;

        /// <summary>The undo entries, oldest first: the file changed and the copy made before (null when it was created).</summary>
        public IReadOnlyList<(string Target, string? Backup)> Entries => _entries.Reverse().ToList();

        /// <summary>Restores undo entries saved with a session (oldest first). Entries whose copy is gone are skipped.</summary>
        public int Restore(IEnumerable<(string Target, string? Backup)> entries)
        {
            int restored = 0;
            foreach (var entry in entries)
            {
                if (entry.Backup is not null && !File.Exists(entry.Backup)) continue;
                _entries.Push(entry);
                restored++;
            }

            return restored;
        }

        /// <summary>Increases with every change and every undo.</summary>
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

        public void Save(string fullPath)
        {
            string? backup = null;
            if (File.Exists(fullPath))
            {
                Directory.CreateDirectory(_directory);
                backup = Path.Combine(_directory, $"{++_sequence:D4}_{Path.GetFileName(fullPath)}");
                File.Copy(fullPath, backup, overwrite: true);
            }

            _entries.Push((fullPath, backup));
            _journal.Add((++Version, fullPath));
        }

        /// <summary>Restores the most recently changed file (or deletes it if the agent created it).</summary>
        public string? Undo()
        {
            if (_entries.Count == 0) return null;
            var entry = _entries.Pop();
            if (entry.Backup is null)
            {
                if (File.Exists(entry.Target)) File.Delete(entry.Target);
            }
            else
            {
                File.Copy(entry.Backup, entry.Target, overwrite: true);
            }

            _journal.Add((++Version, entry.Target));
            return entry.Target;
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
