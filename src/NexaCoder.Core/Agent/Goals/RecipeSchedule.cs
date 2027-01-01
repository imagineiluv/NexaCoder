using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Goals
{
    public sealed record ScheduleJobResult(string Id, string Status, RecipeRunResult? Evidence = null, string? Reason = null);

    public sealed record ScheduleRunResult(bool Succeeded, string? ManifestSha256, IReadOnlyList<ScheduleJobResult> Jobs, string? Error = null)
    {
        /// <summary>Only outcomes durably recorded at this invocation, including blocked checks.</summary>
        public int FreshOutcomeCount => Jobs.Count(j => j.Evidence != null);
        /// <summary>Only new verified successes, not duplicate or waiting jobs.</summary>
        public int FreshPassedCount => Jobs.Count(j => j.Status == "passed" && j.Evidence?.Passed == true);
        public string ToJson() => JsonSerializer.Serialize(this, RecipeSchedule.JsonOptions);
    }

    /// <summary>Explicit one-shot, check-only scheduler. No timers, polling, agent, MCP, process, network or equipment IO.</summary>
    public static class RecipeSchedule
    {
        internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        const int MaxManifestBytes = 32 * 1024, MaxReceiptBytes = 256 * 1024, MaxJobs = 8;
        const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        static readonly Regex Name = new(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);
        static readonly Regex Device = new(@"\A(?:con|prn|aux|nul|clock\$|conin\$|conout\$|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|\z)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        sealed record Job(string Id, string Recipe, string Sha256, DateTimeOffset? DueUtc, string? Event);
        sealed record Receipt(string Id, string Fingerprint, string ManifestSha256, string ObservedUtc, string Status, RecipeRunResult? Evidence = null);
        sealed class Blocked : Exception { public Blocked(string message) : base(message) { } }

        /// <param name="eventName">Null selects due UTC jobs; otherwise selects only jobs with this exact event name.</param>
        /// <param name="clock">UTC clock injection for deterministic boundary tests.</param>
        public static async Task<ScheduleRunResult> RunAsync(string manifestPath, ToolContext context, string? eventName,
            CancellationToken cancellationToken, Func<DateTimeOffset>? clock = null)
        {
            clock ??= () => DateTimeOffset.UtcNow;
            var results = new List<ScheduleJobResult>();
            string? digest = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (eventName != null && !Name.IsMatch(eventName)) throw new Blocked("Invalid event name.");
                if (Compat.IsWindows)
                {
                    var volume = Path.GetPathRoot(context.Root);
                    if (string.IsNullOrEmpty(volume) || volume.StartsWith("\\", StringComparison.Ordinal) ||
                        new DriveInfo(volume).DriveType == DriveType.Network) throw new Blocked("Schedule requires a local workspace.");
                }
                var full = Resolve(context, manifestPath);
                if (await context.AuthorizeAsync("read", full, "Read local schedule", null, cancellationToken).ConfigureAwait(false) != null)
                    throw new Blocked("Schedule read permission denied.");
                if (!PathUtil.IsUnder(context.Root, full)) throw new Blocked("Unsafe schedule path.");
                using var manifest = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                var bytes = ReadBounded(manifest, Math.Min(MaxManifestBytes, context.Limits.MaxFileBytes), cancellationToken);
                digest = Hash(bytes);
                var jobs = Parse(bytes, context);
                if (!PathUtil.IsUnder(context.Root, full)) throw new Blocked("Schedule path changed during read.");
                var now = clock().ToUniversalTime();
                bool Due(Job job) => eventName == null ? job.DueUtc is { } due && due <= now : job.Event == eventName;
                if (!jobs.Any(Due))
                {
                    foreach (var job in jobs) results.Add(Waiting(job));
                    return new ScheduleRunResult(true, digest, results);
                }

                cancellationToken.ThrowIfCancellationRequested();
                string stateRoot = Path.Combine(context.Root, StateDirectory.Name);
                string state = Path.Combine(stateRoot, "scheduled-checks");
                string ignore = Path.Combine(stateRoot, ".gitignore");
                string lockFile = Path.Combine(state, "scheduler.lock");
                // Internal state only in workspace, never follow existing links/reparse points.
                if (!PathUtil.IsUnder(context.Root, state) || !PathUtil.IsUnder(context.Root, ignore) || !PathUtil.IsUnder(context.Root, lockFile))
                    throw new Blocked("Unsafe schedule state directory.");
                Directory.CreateDirectory(stateRoot);
                if (!PathUtil.IsUnder(context.Root, ignore)) throw new Blocked("Unsafe state ignore file.");
                if (!File.Exists(ignore))
                {
                    try
                    {
                        using var ignoreStream = new FileStream(ignore, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                        byte[] contents = Encoding.UTF8.GetBytes("*\n");
                        ignoreStream.Write(contents, 0, contents.Length);
                        ignoreStream.Flush(true);
                    }
                    catch (IOException) when (File.Exists(ignore)) { } // another normal local invocation created it
                }
                Directory.CreateDirectory(state);
                if (!PathUtil.IsUnder(context.Root, lockFile)) throw new Blocked("Unsafe scheduler lock.");
                FileStream gate;
                try { gate = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { throw new Blocked("Scheduler busy or state lock unavailable. No jobs started."); }
                using (gate)
                {
                    foreach (var job in jobs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!Due(job)) { results.Add(Waiting(job)); continue; }
                        results.Add(await CheckAsync(job, context, state, digest, clock, cancellationToken).ConfigureAwait(false));
                    }
                }
                return new ScheduleRunResult(results.All(r => r.Status is "passed" or "already_passed" or "not_due" or "event_wait"), digest, results);
            }
            catch (Blocked ex) { return new ScheduleRunResult(false, digest, results, ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or JsonException or NotSupportedException or InvalidOperationException)
            { return new ScheduleRunResult(false, digest, results, "Schedule or receipt is unreadable, malformed, inaccessible or unsafe."); }

            ScheduleJobResult Waiting(Job j) => new(j.Id, j.Event != null ? "event_wait" : "not_due");
        }

        static async Task<ScheduleJobResult> CheckAsync(Job job, ToolContext context, string state, string digest,
            Func<DateTimeOffset> clock, CancellationToken ct)
        {
            var prefix = Path.Combine(state, "job-" + job.Id.ToLowerInvariant());
            var pending = prefix + ".pending.json";
            var final = prefix + ".result.json";
            if (!PathUtil.IsUnder(context.Root, pending) || !PathUtil.IsUnder(context.Root, final))
                return new ScheduleJobResult(job.Id, "unknown", Reason: "Unsafe receipt path; no job dispatched.");
            string fingerprint = Hash(JsonSerializer.SerializeToUtf8Bytes(job with { Id = job.Id.ToLowerInvariant() }, JsonOptions));
            if (File.Exists(pending) || File.Exists(final))
            {
                // A pending record alone or a damaged/conflicting pair never permits automatic replay.
                // A previous passed receipt is not evidence of the current artifact.
                try
                {
                    using var p = ReadReceipt(pending);
                    using var f = ReadReceipt(final);
                    ExactFields(p.RootElement, "id", "fingerprint", "manifestSha256", "observedUtc", "status", "evidence");
                    ExactFields(f.RootElement, "id", "fingerprint", "manifestSha256", "observedUtc", "status", "evidence");
                    if (!Matches(p.RootElement, job, fingerprint, "pending") ||
                        !Matches(f.RootElement, job, fingerprint, null) ||
                        p.RootElement.GetProperty("evidence").ValueKind != JsonValueKind.Null ||
                        Text(p.RootElement, "manifestSha256") != Text(f.RootElement, "manifestSha256") ||
                        !ExecutableRecipe.IsDigest(Text(p.RootElement, "manifestSha256")))
                        return Unknown();
                    var status = f.RootElement.GetProperty("status").GetString();
                    if (status is not ("passed" or "failed" or "blocked")) return Unknown();
                    if (!f.RootElement.TryGetProperty("evidence", out var evidence) || evidence.ValueKind != JsonValueKind.Object ||
                        !evidence.TryGetProperty("passed", out var passed) || passed.ValueKind != (status == "passed" ? JsonValueKind.True : JsonValueKind.False) ||
                        !evidence.TryGetProperty("cannotRun", out var cannotRun) || cannotRun.ValueKind != (status == "blocked" ? JsonValueKind.True : JsonValueKind.False) ||
                        Text(evidence, "recipePath") != job.Recipe ||
                        (status == "passed" && !string.Equals(Text(evidence, "recipeSha256"), job.Sha256, StringComparison.OrdinalIgnoreCase)))
                        return Unknown();
                    return new ScheduleJobResult(job.Id, "already_" + status, Reason: "Previously recorded outcome; not rerun or reverified.");
                }
                catch (Exception ex) when (ex is Blocked or IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or KeyNotFoundException)
                { return Unknown(); }
            }

            ct.ThrowIfCancellationRequested();
            string Time() => clock().ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
            // CreateNew + durable flush before checking: a process interruption leaves a visible unknown.
            if (!PathUtil.IsUnder(context.Root, pending)) return Unknown();
            WriteNew(pending, new Receipt(job.Id, fingerprint, digest, Time(), "pending"));
            ct.ThrowIfCancellationRequested();
            var evidenceResult = await ExecutableRecipe.RunAsync(job.Recipe, context, ct, job.Sha256).ConfigureAwait(false);
            string outcome = evidenceResult.Passed ? "passed" : evidenceResult.CannotRun ? "blocked" : "failed";
            // Once we have an outcome, commit it even if cancellation just arrived. Never claim completion without it.
            var receipt = new Receipt(job.Id, fingerprint, digest, Time(), outcome, evidenceResult);
            string temp = final + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!PathUtil.IsUnder(context.Root, temp) || !PathUtil.IsUnder(context.Root, final))
                    return Unknown();
                WriteNew(temp, receipt);
                if (!PathUtil.IsUnder(context.Root, final)) return Unknown();
                File.Move(temp, final); // never replaces a pre-existing result
                return new ScheduleJobResult(job.Id, outcome, evidenceResult);
            }
            finally
            {
                if (PathUtil.IsUnder(context.Root, temp) && File.Exists(temp)) File.Delete(temp);
            }
            ScheduleJobResult Unknown() => new(job.Id, "unknown", Reason: "Existing receipt incomplete, malformed or different; review it and choose a new job ID explicitly.");
        }

        static bool Matches(JsonElement e, Job job, string fingerprint, string? status)
            => e.ValueKind == JsonValueKind.Object &&
               e.TryGetProperty("id", out var id) && string.Equals(id.GetString(), job.Id, StringComparison.OrdinalIgnoreCase) &&
               e.TryGetProperty("fingerprint", out var fp) && fp.GetString() == fingerprint &&
               (status == null || (e.TryGetProperty("status", out var st) && st.GetString() == status));

        static JsonDocument ReadReceipt(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bytes = ReadBounded(stream, MaxReceiptBytes, CancellationToken.None);
            var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            try { ValidateUnique(doc.RootElement); return doc; }
            catch { doc.Dispose(); throw; }
        }

        static void ValidateUnique(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in e.EnumerateObject())
                {
                    if (!names.Add(prop.Name)) throw new Blocked("Duplicate receipt field.");
                    ValidateUnique(prop.Value);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var child in e.EnumerateArray()) ValidateUnique(child);
        }

        static void WriteNew(string path, Receipt receipt)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, JsonOptions);
            if (bytes.Length > MaxReceiptBytes) throw new Blocked("Schedule receipt exceeds its bound; outcome unconfirmed.");
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }

        static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        static byte[] ReadBounded(FileStream stream, long limit, CancellationToken ct)
        {
            int length = checked((int)Math.Min(stream.Length, int.MaxValue));
            if (length > limit) throw new Blocked("Schedule or receipt exceeds byte limit.");
            var bytes = new byte[length];
            for (int offset = 0; offset < length;)
            {
                ct.ThrowIfCancellationRequested();
                int read = stream.Read(bytes, offset, length - offset);
                if (read == 0) throw new IOException("Unexpected EOF.");
                offset += read;
            }
            if (stream.ReadByte() != -1) throw new Blocked("Schedule or receipt changed during read.");
            return bytes;
        }

        static string Resolve(ToolContext context, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || path != path.Trim() ||
                path.Any(c => char.IsControl(c) || c is ':' or '*' or '?' or '"' or '\'' or '`' or '<' or '>' or '|') ||
                Path.IsPathRooted(path) || path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("\\", StringComparison.Ordinal) ||
                path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) ||
                path.Split('/', '\\').Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith(".", StringComparison.Ordinal) ||
                    p.EndsWith(" ", StringComparison.Ordinal) || Device.IsMatch(p) ||
                    p.Equals(".nexacoder", StringComparison.OrdinalIgnoreCase) || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new Blocked("Schedule paths must be literal local workspace-relative files.");
            var full = context.ResolvePath(path);
            if (!PathUtil.IsUnder(context.Root, full) || PathUtil.Comparer.Equals(context.Root, full))
                throw new Blocked("Schedule path is outside workspace or unsafe.");
            return full;
        }

        static Job[] Parse(byte[] bytes, ToolContext context)
        {
            // Allow an ordinary UTF-8 BOM; standard JSON parser deals with all other malformed data.
            int start = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(bytes, start, bytes.Length - start), new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            ExactFields(root, "version", "jobs");
            if (root.GetProperty("version").ValueKind != JsonValueKind.Number || !root.GetProperty("version").TryGetInt32(out int version) || version != 1)
                throw new Blocked("Unsupported schedule version.");
            var jobs = root.GetProperty("jobs");
            if (jobs.ValueKind != JsonValueKind.Array || jobs.GetArrayLength() < 1 || jobs.GetArrayLength() > MaxJobs)
                throw new Blocked("Schedule needs 1-8 jobs.");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<Job>();
            foreach (var e in jobs.EnumerateArray())
            {
                bool timed = e.TryGetProperty("dueUtc", out var dueElement);
                ExactFields(e, "id", "recipe", "sha256", timed ? "dueUtc" : "event");
                string id = Text(e, "id"), recipe = Text(e, "recipe"), sha = Text(e, "sha256");
                if (!Name.IsMatch(id) || !ids.Add(id)) throw new Blocked("Invalid or duplicate schedule job ID.");
                if (!ExecutableRecipe.IsDigest(sha)) throw new Blocked("Schedule requires pinned recipe SHA-256.");
                Resolve(context, recipe); // preflight every job, including future/event jobs
                DateTimeOffset? due = null;
                string? eventName = null;
                if (timed)
                {
                    if (dueElement.ValueKind != JsonValueKind.String ||
                        !DateTimeOffset.TryParseExact(dueElement.GetString(), TimestampFormat, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                        throw new Blocked("dueUtc must be UTC yyyy-MM-ddTHH:mm:ssZ.");
                    due = parsed;
                }
                else
                {
                    eventName = Text(e, "event");
                    if (!Name.IsMatch(eventName)) throw new Blocked("Invalid event name.");
                }
                result.Add(new Job(id, recipe, sha.ToUpperInvariant(), due, eventName));
            }
            return result.ToArray();
        }

        static string Text(JsonElement e, string key)
        {
            var v = e.GetProperty(key);
            return v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new Blocked("Expected a literal string: " + key);
        }

        static void ExactFields(JsonElement e, params string[] keys)
        {
            if (e.ValueKind != JsonValueKind.Object) throw new Blocked("Expected schedule object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in e.EnumerateObject())
                if (!keys.Contains(p.Name, StringComparer.Ordinal) || !seen.Add(p.Name)) throw new Blocked("Unexpected or duplicate schedule field.");
            if (seen.Count != keys.Length) throw new Blocked("Missing schedule field.");
        }
    }
}
