using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    internal sealed class MapFileSet
    {
        internal sealed record Edit(byte[] Original,byte[] Draft);
        readonly Dictionary<string,Edit> changes = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,string> revisions;
        readonly string backupFolder;
        internal readonly List<string> Preview = new();

        internal MapFileSet(Dictionary<string,string> observed,string backup)
        {
            revisions = observed;
            backupFolder = backup;
        }

        internal void Prepare(string path,byte[] original,byte[] draft)
        {
            if (BackupStore.HashBytes(original) != revisions[path] || original.SequenceEqual(draft))
                throw new IOException("Source changed or empty edit • " + path);
            changes.Add(path,new Edit(original,draft));
        }

        internal void Rename(string root,string map,string settings,string block,string name,JsonArray patches)
        {
            var allowed = revisions.Keys.Where(p => !PathUtil.Comparer.Equals(p,settings))
                .ToDictionary(p => PathUtil.Relative(root,p),p => p,StringComparer.OrdinalIgnoreCase);
            foreach (var patch in patches.OfType<JsonObject>())
            {
                string file = patch["file"]!.GetValue<string>();
                if (!allowed.TryGetValue(file,out var path) || !PathUtil.IsSafePath(path))
                    throw new InvalidDataException("Unexpected file in rename preview.");
                var bytes = File.ReadAllBytes(path);
                var input = TextFile.Decode(bytes);
                var text = input.Text;
                string Digest(string s) => BackupStore.HashBytes(Encoding.UTF8.GetBytes(s)).ToLowerInvariant();
                if (Digest(text) != patch["sourceRevision"]!.GetValue<string>() ||
                    !TextFile.Encoded(text,input.Format).SequenceEqual(bytes))
                    throw new InvalidDataException("Stale revision or mixed line endings • " + file);
                int previous = text.Length;
                var lines = new List<int>();
                var draft = new StringBuilder(text);
                foreach (var entry in patch["positions"]!.AsArray())
                {
                    int start = entry!.GetValue<int>();
                    if (start < 0 || start > previous-block.Length ||
                        !text.Substring(start,block.Length).Equals(block,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Invalid or overlapping edit.");
                    draft.Remove(start,block.Length).Insert(start,name);
                    previous = start;
                    lines.Add(start);
                }
                string output = draft.ToString();
                if (Digest(output) != patch["targetRevision"]!.GetValue<string>())
                    throw new InvalidDataException("Draft revision mismatch.");
                int line = 1, cursor = 0;
                lines.Reverse();
                foreach (int start in lines)
                {
                    while (cursor < start) if (text[cursor++] == '\n') line++;
                    Preview.Add($"{file}  •  line {line}  •  {text.Substring(start,block.Length)} → {name}");
                }
                Prepare(path,bytes,TextFile.Encoded(output,input.Format));
            }
            if (!changes.ContainsKey(map)) throw new InvalidDataException("Missing MAP change.");
        }

        internal void Commit(bool undo,Action<int>? afterWrite = null)
        {
            var locks = new Dictionary<string,FileStream>(StringComparer.OrdinalIgnoreCase);
            var touched = new List<string>();
            static void Write(FileStream file,byte[] data)
            {
                file.Position = 0;
                file.Write(data,0,data.Length);
                file.SetLength(data.Length);
                file.Flush(true);
            }
            byte[] Prior(string file) => undo ? changes[file].Draft : changes[file].Original;
            byte[] Next(string file) => undo ? changes[file].Original : changes[file].Draft;
            try
            {
                // Hold all source handles through the final write and any rollback.
                foreach (var path in revisions.Keys.OrderBy(p => p,StringComparer.OrdinalIgnoreCase))
                {
                    bool write = changes.ContainsKey(path);
                    if (!PathUtil.IsSafePath(path)) throw new IOException("Unsafe file path.");
                    var stream = new FileStream(path,FileMode.Open,write ? FileAccess.ReadWrite : FileAccess.Read,
                        write ? FileShare.None : FileShare.Read);
                    locks.Add(path,stream);
                    if (stream.Length > 4194304) throw new IOException("Source too large.");
                    using var copy = new MemoryStream();
                    stream.CopyTo(copy);
                    if (!PathUtil.IsSafePath(path) || BackupStore.HashBytes(copy.ToArray()) != revisions[path])
                        throw new IOException("Source changed • " + path);
                }
                var backup = new BackupStore(Path.Combine(backupFolder,Guid.NewGuid().ToString("N")));
                foreach (string file in changes.Keys) backup.SaveObserved(file,Prior(file));
                foreach (string file in changes.Keys)
                {
                    touched.Add(file);
                    Write(locks[file],Next(file));
                    afterWrite?.Invoke(touched.Count);
                }
                foreach (string file in changes.Keys) revisions[file] = BackupStore.HashBytes(Next(file));
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                foreach (string file in touched.AsEnumerable().Reverse())
                    try { Write(locks[file],Prior(file)); }
                    catch (Exception error) { errors.Add(error); }
                if (errors.Count > 1) throw new AggregateException("Rollback incomplete. Check backups in " + backupFolder,errors);
                throw;
            }
            finally { foreach (var stream in locks.Values) stream.Dispose(); }
        }
    }
}
