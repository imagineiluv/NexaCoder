using System;
using System.IO;
using System.Text.Json;
using NexaSwarmer.Core;
using Xunit;

namespace NexaSwarmer.Tests
{
    public sealed class StageProgressTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "swarm-progress-" + Guid.NewGuid().ToString("N"));
        readonly Job job = new Job { Id = Guid.NewGuid().ToString("N"), Lease = Guid.NewGuid().ToString("N"), Stage = Stage.Develop };
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
        string Run() => Path.Combine(root, job.Id, job.Lease!);
        StageProgress Sample() => new StageProgress { Stage = job.Stage, ExecutionId = job.Lease!, UpdatedUtc = DateTimeOffset.UtcNow, ElapsedMilliseconds = 1500, ToolName = "read", RelativePath = "src/Calc.cs", Steps = 1 };
        void Put(StageProgress progress)
        {
            Directory.CreateDirectory(Run());
            File.WriteAllText(Path.Combine(Run(), "progress.json"), JsonSerializer.Serialize(progress, JobStore.Json));
        }
        [Fact] public void CurrentLeaseReceivesOnlyWellFormedBoundedProgress()
        {
            Put(Sample());
            var actual = StageProgress.TryRead(root, job);
            Assert.NotNull(actual);
            Assert.Equal("src/Calc.cs", actual!.RelativePath);
            Assert.Null(actual.PromptTokens);
            Assert.Equal(1500L, actual.ElapsedMilliseconds);
        }
        [Fact] public void StaleLeaseStageOrCompletedJobCannotExposeProgress()
        {
            var mismatch = Sample(); mismatch.ExecutionId = Guid.NewGuid().ToString("N"); Put(mismatch);
            Assert.Null(StageProgress.TryRead(root, job));
            mismatch = Sample(); mismatch.Stage = Stage.Plan; Put(mismatch);
            Assert.Null(StageProgress.TryRead(root, job));
            Put(Sample()); job.Stage = Stage.Approved;
            Assert.Null(StageProgress.TryRead(root, job));
        }
        [Theory]
        [InlineData("../secrets.txt")]
        [InlineData("C:/secret.txt")]
        [InlineData("/etc/passwd")]
        [InlineData("src/./item.cs")]
        public void UntrustedPathNeverReadBack(string path)
        {
            var p = Sample(); p.RelativePath = path; Put(p);
            Assert.Null(StageProgress.TryRead(root, job));
        }
        [Fact] public void OversizeOrInvalidCountersAreRejected()
        {
            var p = Sample(); p.PromptTokens = -1; Put(p);
            Assert.Null(StageProgress.TryRead(root, job));
            File.WriteAllText(Path.Combine(Run(), "progress.json"), new string('a', 9000));
            Assert.Null(StageProgress.TryRead(root, job));
        }
    }
}