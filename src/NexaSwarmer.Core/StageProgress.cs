using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NexaSwarmer.Core
{
    /// <summary>Diagnostic metadata only; never approval or execution evidence.</summary>
    public sealed class StageProgress
    {
        public Stage Stage { get; set; }
        public string ExecutionId { get; set; } = "";
        public DateTimeOffset UpdatedUtc { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public string? ToolName { get; set; }
        public string? RelativePath { get; set; }
        public int? Steps { get; set; }
        public long? PromptTokens { get; set; }
        public long? CompletionTokens { get; set; }

        public static bool IsRelativePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || path!.Length > 512 || path.Any(c => char.IsControl(c) || c == ':')) return false;
            return path.Replace('\\','/').Split('/').All(s => !string.IsNullOrWhiteSpace(s) && s != "." && s != "..");
        }

        public static StageProgress? TryRead(string runsRoot, Job job)
        {
            if (job == null || !Guid.TryParseExact(job.Id, "N", out _) || !Guid.TryParseExact(job.Lease, "N", out _) ||
                !(ProjectProfile.IsModelRole(job.Stage) || job.Stage == Stage.Test)) return null;
            try
            {
                string full = Path.GetFullPath(Path.Combine(runsRoot, job.Id, job.Lease!, "progress.json"));
                for (string? p = full; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                    if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return null;
                using var f = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (f.Length <= 0 || f.Length > 8192) return null;
                var v = JsonSerializer.Deserialize<StageProgress>(f, JobStore.Json);
                if (v == null || v.Stage != job.Stage || v.ExecutionId != job.Lease ||
                    v.UpdatedUtc < job.CreatedUtc || v.UpdatedUtc > DateTimeOffset.UtcNow.AddSeconds(5) ||
                    v.ElapsedMilliseconds < 0 || v.Steps < 0 || v.PromptTokens < 0 || v.CompletionTokens < 0 ||
                    (v.ToolName != null && !Regex.IsMatch(v.ToolName, @"\A[a-z][a-z0-9_]{0,39}\z", RegexOptions.CultureInvariant)) ||
                    (v.RelativePath != null && !IsRelativePath(v.RelativePath))) return null;
                return v;
            }
            catch (Exception e) when (e is IOException || e is JsonException || e is ArgumentException || e is UnauthorizedAccessException || e is NotSupportedException) { return null; }
        }
    }
}