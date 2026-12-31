using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    // Separate, immutable files let concurrent graph windows retain both attempts.
    internal sealed class CoverageJournal
    {
        readonly string folder;
        readonly string scope;
        internal static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NexaCoder","Coverage");
        internal CoverageJournal(string root,string path,string profile,string plan)
        {
            scope = BackupStore.HashBytes(JsonSerializer.SerializeToUtf8Bytes(new[]
                { "v1",Path.GetFullPath(path),BackupStore.HashBytes(Encoding.UTF8.GetBytes(TextFile.NormalizeNewLines(profile))),plan }));
            folder = Path.Combine(root,scope);
        }

        internal DateTime Append(JsonObject data)
        {
            Directory.CreateDirectory(folder);
            // File names need a stable ordering even when Windows returns the same clock tick twice.
            using var gate = new System.Threading.Mutex(false,@"Local\NexaCoderCoverage" + scope);
            try
            {
                if (!gate.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("Coverage storage busy.");
            }
            catch (System.Threading.AbandonedMutexException) { }
            try { return Write(data); }
            finally { gate.ReleaseMutex(); }
        }

        DateTime Write(JsonObject data)
        {
            var now = DateTime.UtcNow;
            var previous = Directory.EnumerateFiles(folder,"*.json").Select(Path.GetFileName)
                .OrderByDescending(n => n,StringComparer.Ordinal).FirstOrDefault();
            if (previous != null && previous.Length > 19 &&
                long.TryParse(previous.Substring(0,19),NumberStyles.None,CultureInfo.InvariantCulture,out long ticks) &&
                ticks >= now.Ticks) now = new DateTime(ticks + 1,DateTimeKind.Utc);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { scope,utc = now,data });
            if (bytes.Length > 1024 * 1024) throw new IOException("Coverage record too large.");
            var name = now.Ticks.ToString("D19",CultureInfo.InvariantCulture) + "-" + BackupStore.HashBytes(bytes);
            string temporary = Path.Combine(folder,Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var file = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    file.Write(bytes,0,bytes.Length);
                    file.Flush(true);
                }
                File.Move(temporary,Path.Combine(folder,name + ".json"));
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return now;
        }

        internal IEnumerable<(DateTime Time,JsonObject Data)> Read()
        {
            if (!Directory.Exists(folder)) yield break;
            foreach (string file in Directory.GetFiles(folder,"*.json").OrderBy(p => p,StringComparer.Ordinal))
            {
                if (new FileInfo(file).Length > 1024 * 1024) throw new InvalidDataException("Oversized coverage record.");
                var bytes = File.ReadAllBytes(file);
                var record = JsonNode.Parse(bytes)!.AsObject();
                DateTime time = record["utc"]!.GetValue<DateTime>();
                if (record["scope"]!.GetValue<string>() != scope ||
                    Path.GetFileNameWithoutExtension(file) != time.Ticks.ToString("D19",CultureInfo.InvariantCulture) + "-" + BackupStore.HashBytes(bytes))
                    throw new InvalidDataException("Coverage record mismatch. Check " + file);
                yield return (time,record["data"]!.AsObject());
            }
        }
    }

    public sealed class ScenarioCoverage
    {
        public sealed record Run(DateTime Time,string Id,string State,bool Modified,IReadOnlyDictionary<int,string> Steps)
        {
            public int Completed => Steps.Values.Count(s => s is "Done" or "Pass");
            public string Summary => $"{Time.ToLocalTime():g} • {State} • {Completed}/{Steps.Count} steps completed" +
                (Modified ? " • modified debug run" : "") + " • " + Id;
        }

        readonly CoverageJournal journal;
        public ScenarioCoverage(string path,string profile,string mode,string scenario,string? root = null)
        {
            journal = new CoverageJournal(root ?? CoverageJournal.DefaultRoot,path,profile,
                JsonSerializer.Serialize(new[]{"scenario",mode,scenario}));
        }

        public void Save(ScenarioProgress progress)
        {
            if (progress.State is "paused" or "running" or "cancelling" || progress.Visible == null)
                throw new InvalidOperationException("Missing final plan.");
            var steps = new JsonObject();
            foreach (int i in progress.Visible)
                steps.Add(i.ToString(CultureInfo.InvariantCulture),progress.Results.TryGetValue(i,out var value) ? value : "Not run");
            journal.Append(new JsonObject { ["id"] = progress.RunId, ["state"] = progress.State,
                ["modified"] = progress.Modified, ["steps"] = steps });
        }

        public IReadOnlyList<Run> Read() => journal.Read().Select(item => new Run(item.Time,
            item.Data["id"]!.GetValue<string>(),item.Data["state"]!.GetValue<string>(),item.Data["modified"]!.GetValue<bool>(),
            item.Data["steps"]!.AsObject().ToDictionary(p => int.Parse(p.Key,CultureInfo.InvariantCulture),
                p => p.Value!.GetValue<string>()))).Reverse().ToList();
    }
}
