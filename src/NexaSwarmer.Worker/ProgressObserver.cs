using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaSwarmer.Core;

namespace NexaSwarmer.Worker
{
    /// <summary>Best-effort bounded stage metadata. It cannot be used as QA proof.</summary>
    internal sealed class ProgressObserver : NullAgentObserver, IDisposable
    {
        public static ProgressObserver? Current { get; private set; }
        readonly object gate = new object();
        readonly Stopwatch elapsed = Stopwatch.StartNew();
        readonly string path;
        readonly StageProgress snapshot;
        readonly Timer heartbeat;
        HashSet<string> tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? root;
        int previousStep, baseSteps;
        long lastWrite = -1000;
        bool disposed;

        public ProgressObserver(WorkerRequest request)
        {
            path = Path.Combine(request.RunDirectory, "progress.json");
            snapshot = new StageProgress { Stage = request.Job.Stage, ExecutionId = request.Job.Lease! };
            Current = this;
            lock (gate) Publish(true);
            heartbeat = new Timer(_ => { lock (gate) Publish(true); }, null, 2000, 2000);
        }

        public void BeginSegment(string workspace, IEnumerable<string> inventory)
        {
            lock (gate)
            {
                root = workspace;
                tracked = new HashSet<string>(inventory, StringComparer.OrdinalIgnoreCase);
                baseSteps += previousStep; previousStep = 0;
                snapshot.ToolName = null; snapshot.RelativePath = null;
                Publish(true);
            }
        }
        public override void OnStepStart(int step)
        {
            lock (gate)
            {
                previousStep = Math.Max(previousStep, step);
                snapshot.Steps = baseSteps + previousStep;
                snapshot.ToolName = null; snapshot.RelativePath = null;
                Publish(false);
            }
        }
        public override void OnUsage(TokenUsage usage)
        {
            lock (gate)
            {
                if (usage.PromptTokens < 0 || usage.CompletionTokens < 0) return;
                snapshot.PromptTokens = (snapshot.PromptTokens ?? 0) + usage.PromptTokens;
                snapshot.CompletionTokens = (snapshot.CompletionTokens ?? 0) + usage.CompletionTokens;
                Publish(false);
            }
        }
        public override void OnToolCall(ToolCall call, string summary)
        {
            lock (gate)
            {
                snapshot.ToolName = call.Name == "read" || call.Name == "edit" || call.Name == "write" ||
                    call.Name == "list_files" || call.Name == "find_symbol" ? call.Name : "tool";
                snapshot.RelativePath = null;
                // Only paths in the authorized tracked inventory, never arbitrary model strings.
                try
                {
                    using var document = JsonDocument.Parse(call.Arguments);
                    var top = document.RootElement;
                    if (root != null && top.ValueKind == JsonValueKind.Object && top.TryGetProperty("path", out var p) &&
                        p.ValueKind == JsonValueKind.String && p.GetString() is string relative &&
                        tracked.Contains(relative) && StageProgress.IsRelativePath(relative) && AgentRunner.SafeFile(relative, root))
                        snapshot.RelativePath = relative.Replace('\\','/');
                }
                catch (JsonException) { }
                Publish(false);
            }
        }
        void Publish(bool force)
        {
            if (disposed || (!force && elapsed.ElapsedMilliseconds - lastWrite < 200)) return;
            snapshot.UpdatedUtc = DateTimeOffset.UtcNow; snapshot.ElapsedMilliseconds = elapsed.ElapsedMilliseconds;
            string temp = path + ".tmp";
            try
            {
                using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                { JsonSerializer.Serialize(f, snapshot, JobStore.Json); f.Flush(); }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                lastWrite = elapsed.ElapsedMilliseconds;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            { /* UI diagnostic failure must not abort owned work. */ }
        }
        public void Dispose()
        {
            heartbeat.Dispose();
            lock (gate) { Publish(true); disposed = true; if (ReferenceEquals(Current, this)) Current = null; }
        }
    }
}