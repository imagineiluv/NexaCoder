using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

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

    /// <summary>Copies files before they are modified so changes can be undone (most recent first).</summary>
    public sealed class BackupStore
    {
        readonly string _directory;
        readonly Stack<(string Target, string? Backup)> _entries = new();
        int _sequence;

        public BackupStore(string directory) => _directory = directory;

        public int Count => _entries.Count;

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

            return entry.Target;
        }
    }

    /// <summary>The per-repository .nexacoder folder (sessions, backups). It ignores itself in git.</summary>
    public static class StateDirectory
    {
        public static string Ensure(string root)
        {
            var dir = Path.Combine(root, ".nexacoder");
            Directory.CreateDirectory(dir);
            var ignore = Path.Combine(dir, ".gitignore");
            if (!File.Exists(ignore)) File.WriteAllText(ignore, "*\n");
            return dir;
        }
    }
}
