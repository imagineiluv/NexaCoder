using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaSwarmer.Core;
namespace NexaSwarmer.Server
{
    internal sealed class Coordinator
    {
        readonly JobStore store;
        readonly Dictionary<string, ProjectProfile> profiles;
        readonly string directory;
        readonly string worker;
        public Coordinator(JobStore store, ServerConfig config, string directory, string worker)
        {
            this.store = store; this.directory = directory; this.worker = worker;
            profiles = config.Projects.ToDictionary(p => p.Id, StringComparer.Ordinal);
            foreach (var p in profiles.Values) p.Validate();
        }
        // Only identifiers are returned over API, never secrets or local repository paths.
        public string[] Projects => profiles.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        public Job Create(CreateJobRequest request)
        {
            if (!profiles.TryGetValue(request.ProjectId, out var profile)) throw new ArgumentException("Unknown owner-configured project.");
            return store.Create(profile.Id, request.Goal, Revision(profile));
        }
        public Job RetireInterrupted(string id, bool acknowledged)
        {
            if (!acknowledged || store.Get(id).Stage != Stage.Interrupted) throw new InvalidOperationException("Retirement requires explicit inspection.");
            string runs = Path.Combine(directory, "runs", id);
            if (Directory.Exists(runs))
            {
                foreach (var marker in Directory.EnumerateFiles(runs, "worker.pid", SearchOption.AllDirectories))
                {
                    var fields = File.ReadAllText(marker).Split('|');
                    if (fields.Length != 2 || !int.TryParse(fields[0], out var pid) || !DateTime.TryParse(fields[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var started))
                        throw new InvalidOperationException("Unverifiable worker marker.");
                    try
                    {
                        using var workerProcess = Process.GetProcessById(pid);
                        if (!workerProcess.HasExited && workerProcess.StartTime.ToUniversalTime() == started.ToUniversalTime())
                            throw new InvalidOperationException("Owned worker still running.");
                    }
                    catch (ArgumentException) { /* recorded PID no longer exists */ }
                }
            }
            // A dead marker alone does not prove subprocesses exited. The explicit operator acknowledgment is required.
            return store.RetireInterrupted(id, acknowledged);
        }
        static string Revision(ProjectProfile profile)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(profile, JobStore.Json)))).Replace("-", "").ToLowerInvariant();
        }
        static string Quote(string value)
        {
            var b = new StringBuilder("\""); int n = 0;
            foreach (char c in value) { if (c == '\\') { n++; continue; } b.Append('\\', c == '"' ? n * 2 + 1 : n).Append(c); n = 0; }
            return b.Append('\\', n * 2).Append('"').ToString();
        }
        public async Task LoopAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                var claim = store.ClaimNext();
                if (claim == null) { await Task.Delay(500, stop); continue; }
                try
                {
                    if (!profiles.TryGetValue(claim.ProjectId, out var p) || claim.ProfileRevision != Revision(p))
                        throw new InvalidOperationException("Project profile changed; review required.");
                    var run = Path.Combine(directory, "runs", claim.Id, claim.Lease!);
                    if (Directory.Exists(run)) throw new IOException("Run already exists.");
                    Directory.CreateDirectory(run);
                    var input = Path.Combine(run, "request.json"); var output = Path.Combine(run, "result.json");
                    File.WriteAllText(input, JsonSerializer.Serialize(new WorkerRequest { Job = claim, Profile = p, RunDirectory = run }, JobStore.Json));
                    using var process = Process.Start(new ProcessStartInfo(worker, Quote(input) + " " + Quote(output))
                    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = run }) ?? throw new IOException("Worker did not start.");
                    File.WriteAllText(Path.Combine(run, "worker.pid"), process.Id + "|" + process.StartTime.ToUniversalTime().ToString("o"));
                    // An active stage is not killed/replayed by a simple UI cancel. It finishes or parks as uncertain.
                    while (!process.HasExited)
                    {
                        // A graceful shutdown waits for the owned worker, maintaining the lease.
                        await Task.Delay(250);
                    }
                    if (process.ExitCode != 0 || !File.Exists(output)) throw new IOException("Worker exit/result not verified; inspect execution before retry.");
                    var result = JsonSerializer.Deserialize<StageResult>(File.ReadAllText(output), JobStore.Json) ?? throw new IOException("Missing stage result.");
                    if (claim.Stage == Stage.Test && result.Success)
                    {
                        string expected = Path.Combine(run, "qa.trx");
                        if (!string.Equals(result.EvidencePath, expected, StringComparison.OrdinalIgnoreCase) || !File.Exists(expected))
                            throw new IOException("QA evidence path mismatch.");
                        using var stream = File.OpenRead(expected); using var hash = SHA256.Create();
                        string digest = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant(); stream.Position = 0;
                        var checkedResult = TestEvidence.ReadTrx(stream, result.ExitCode ?? -1);
                        if (digest != result.EvidenceSha256 || !checkedResult.Success || checkedResult.Tests != result.Tests)
                            throw new IOException("QA evidence mismatch.");
                    }
                    var current = store.Get(claim.Id);
                    if (current.Stage == Stage.Cancelled) store.ReleaseCancelled(claim.Id, claim.Lease!);
                    else store.Finish(claim.Id, claim.Lease!, result);
                }
                catch (Exception e)
                {
                    // Unexpected worker termination or timeout may leave a child alive. Stop scheduling pending operator inspection.
                    store.Interrupt(claim.Id, claim.Lease!, "Execution parked: " + e.GetType().Name);
                }
            }
        }
    }
}
