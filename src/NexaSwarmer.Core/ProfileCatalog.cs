using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace NexaSwarmer.Core
{
    /// <summary>Server-owned revisioned local settings. Stale UI or external disk edits never overwrite newer data.</summary>
    public sealed class ProfileCatalog
    {
        readonly string path;
        readonly object gate = new object();
        byte[] bytes;
        public ProfileCatalog(string file)
        {
            path = Path.GetFullPath(file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path))
            {
                try
                {
                    using var created = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    JsonSerializer.Serialize(created, new ServerConfig(), JobStore.Json); created.Flush(true);
                }
                catch (IOException) when (File.Exists(path)) { }
            }
            bytes = ReadBounded();
            Parse(bytes).Validate();
        }
        byte[] ReadBounded()
        {
            if (new FileInfo(path).Length > 65536) throw new InvalidDataException("Configuration exceeds 64 KiB.");
            var data = File.ReadAllBytes(path);
            if (data.Length > 65536) throw new InvalidDataException("Configuration exceeds 64 KiB.");
            return data;
        }
        static ServerConfig Parse(byte[] data) => JsonSerializer.Deserialize<ServerConfig>(new System.Text.UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF'), JobStore.Json)
            ?? throw new InvalidDataException("Missing configuration.");
        internal static string Digest(byte[] data)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }
        public ConfigSnapshot Read()
        {
            lock (gate) return new ConfigSnapshot { Config = Parse(bytes), Revision = Digest(bytes) };
        }
        public ConfigSnapshot Save(string expectedRevision, ServerConfig config, Action<ServerConfig, ServerConfig>? beforeCommit = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            lock (gate)
            {
                // File lock serializes cooperating processes; raw external changes are compared before publication.
                using var fileLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (!StringComparer.Ordinal.Equals(expectedRevision, Digest(bytes)) || Digest(ReadBounded()) != Digest(bytes))
                    throw new InvalidOperationException("Configuration changed; reload the current server settings before saving.");
                var next = JsonSerializer.SerializeToUtf8Bytes(config, JobStore.Json);
                if (next.Length > 65536) throw new ArgumentException("Configuration exceeds 64 KiB.");
                var old = Parse(bytes); var candidate = Parse(next); candidate.Validate();
                if (old.Port != candidate.Port) throw new ArgumentException("Stop the server before changing its listen port.");
                beforeCommit?.Invoke(old, candidate);
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { stream.Write(next, 0, next.Length); stream.Flush(true); }
                    if (Digest(ReadBounded()) != Digest(bytes)) throw new InvalidOperationException("Configuration was edited on disk.");
                    File.Replace(temp, path, null);
                    bytes = next;
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                return Read();
            }
        }
    }
}
