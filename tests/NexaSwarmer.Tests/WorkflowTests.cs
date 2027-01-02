using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NexaSwarmer.Core;
using Xunit;

namespace NexaSwarmer.Tests
{
    public sealed class WorkflowTests : IDisposable
    {
        readonly string dir = Path.Combine(Path.GetTempPath(), "swarm-tests-" + Guid.NewGuid().ToString("N"));
        const string Sha = "0123456789012345678901234567890123456789";
        const string OtherSha = "1123456789012345678901234567890123456789";
        public void Dispose() { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

        [Fact]
        public void WorkflowRequiresIndependentVerifiedEvidenceAndApproval()
        {
            using var store = new JobStore(dir);
            var job = store.Create("project1", "implement task");
            var plan = store.ClaimNext()!;
            Assert.Equal(Stage.Plan, plan.Stage);
            store.Finish(plan.Id, plan.Lease!, new StageResult { Success = true, Detail = "plan" });
            var dev = store.ClaimNext()!;
            Assert.Equal(Stage.Develop, dev.Stage);
            store.Finish(dev.Id, dev.Lease!, new StageResult { Success = true, CandidateSha = Sha });
            var qa = store.ClaimNext()!;
            Assert.Equal(Stage.Test, qa.Stage);
            store.Finish(qa.Id, qa.Lease!, new StageResult { Success = true, CandidateSha = Sha, Tests = 4, FailedTests = 0, ExitCode = 0, EvidencePath = "qa.trx", EvidenceSha256 = new string('a', 64) });
            var review = store.ClaimNext()!;
            Assert.Equal(Stage.Review, review.Stage);
            store.Finish(review.Id, review.Lease!, new StageResult { Success = true, CandidateSha = Sha, Detail = "independent review" });
            Assert.Equal(Stage.AwaitingApproval, store.Get(job.Id).Stage);
            Assert.Null(store.ClaimNext());
            Assert.Throws<InvalidOperationException>(() => store.Approve(job.Id, OtherSha));
            store.Approve(job.Id, Sha);
            Assert.Equal(Stage.Approved, store.Get(job.Id).Stage);
        }
        [Fact]
        public void MissingEvidenceCannotQualifyEvenWhenCountersPass()
        {
            using var store = new JobStore(dir);
            var j = store.Create("p", "goal");
            var plan = store.ClaimNext()!;
            store.Finish(j.Id, plan.Lease!, new StageResult { Success = true });
            var dev = store.ClaimNext()!;
            store.Finish(j.Id, dev.Lease!, new StageResult { Success = true, CandidateSha = Sha });
            var test = store.ClaimNext()!;
            store.Finish(j.Id, test.Lease!, new StageResult { Success = true, CandidateSha = Sha, Tests = 4, ExitCode = 0 });
            Assert.Null(store.Get(j.Id).VerifiedSha);
            Assert.Equal(Stage.Develop, store.Get(j.Id).Stage);
        }
        [Fact]
        public void EmptyOrMismatchedTestsNeverAdvance()
        {
            using var store = new JobStore(dir);
            var job = store.Create("project1", "task");
            var p = store.ClaimNext()!;
            store.Finish(p.Id, p.Lease!, new StageResult { Success = true });
            var d = store.ClaimNext()!;
            store.Finish(d.Id, d.Lease!, new StageResult { Success = true, CandidateSha = Sha });
            var t = store.ClaimNext()!;
            store.Finish(t.Id, t.Lease!, new StageResult { Success = true, CandidateSha = OtherSha, Tests = 0, ExitCode = 0 });
            Assert.Equal(Stage.Develop, store.Get(job.Id).Stage);
            Assert.Null(store.Get(job.Id).VerifiedSha);
        }

        [Fact]
        public void DurableLeaseOnlyOneClaimAndStaleCompletionRejected()
        {
            string id, lease;
            using (var store = new JobStore(dir))
            {
                id = store.Create("project1", "task").Id;
                var all = Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.ClaimNext())).ToArray();
                Task.WaitAll(all);
                var claimed = Assert.Single(all.Select(t => t.Result).Where(j => j != null))!;
                lease = claimed.Lease!;
                Assert.Throws<IOException>(() => new JobStore(dir));
            }
            using (var store = new JobStore(dir))
            {
                Assert.Equal(Stage.Interrupted, store.Get(id).Stage);
                Assert.Null(store.ClaimNext());
                Assert.Throws<InvalidOperationException>(() => store.Finish(id, lease, new StageResult { Success = true }));
                store.RetireInterrupted(id, true);
                Assert.Equal(Stage.Cancelled, store.Get(id).Stage);
            }
        }

        [Fact]
        public void CancelWinsCompletionAndDiscardsLateResultAtomically()
        {
            using var store = new JobStore(dir);
            var job = store.Create("p", "task");
            var claim = store.ClaimNext()!;
            store.Cancel(job.Id);
            store.Create("p", "second task");
            Assert.Null(store.ClaimNext());
            Assert.Throws<InvalidOperationException>(() => store.Finish(job.Id, "not-the-owned-lease", new StageResult { Success = true }));
            var cancelled = store.Finish(job.Id, claim.Lease!, new StageResult { Success = true, Detail = "must not publish", CandidateSha = Sha });
            Assert.Equal(Stage.Cancelled, cancelled.Stage);
            Assert.Null(cancelled.Lease);
            Assert.Null(cancelled.CandidateSha);
            var receipt = Assert.Single(cancelled.History);
            Assert.Equal(RunOutcome.Cancelled, receipt.Outcome);
            Assert.Equal(claim.Lease, receipt.ExecutionId);
            Assert.Equal(Stage.Plan, receipt.Stage);
            Assert.False(receipt.Result.Success);
            Assert.Null(receipt.Result.CandidateSha);
            Assert.DoesNotContain("must not publish",receipt.Result.Detail);
            Assert.Throws<InvalidOperationException>(() => store.Finish(job.Id, claim.Lease!, new StageResult { Success = true }));
            Assert.NotNull(store.ClaimNext());
        }

        [Fact]
        public void CompletionWinsBeforeCancellationWithoutInterruptedState()
        {
            using var store = new JobStore(dir);
            var job = store.Create("p", "task");
            var claim = store.ClaimNext()!;
            var completed = store.Finish(job.Id, claim.Lease!, new StageResult { Success = true, Detail = "plan" });
            Assert.Equal(Stage.Develop, completed.Stage);
            Assert.Null(completed.Lease);
            Assert.Single(completed.History);
            var cancelled = store.Cancel(job.Id);
            Assert.Equal(Stage.Cancelled, cancelled.Stage);
            Assert.Single(cancelled.History);
            Assert.Throws<InvalidOperationException>(() => store.Finish(job.Id, claim.Lease!, new StageResult()));
        }
        [Fact]
        public void FailedAttemptsAreBoundedAndMismatchedEvidenceNeverApproves()
        {
            using var store = new JobStore(dir);
            var j = store.Create("p", "task");
            var p = store.ClaimNext()!;
            store.Finish(p.Id, p.Lease!, new StageResult { Success = true });
            for (int n = 0; n < 3; n++)
            {
                var d = store.ClaimNext()!;
                Assert.Equal(Stage.Develop, d.Stage);
                store.Finish(d.Id, d.Lease!, new StageResult { Success = true, CandidateSha = Sha });
                var q = store.ClaimNext()!;
                store.Finish(q.Id, q.Lease!, new StageResult { Success = true, CandidateSha = Sha, Tests = 2, FailedTests = 0, SkippedTests = 1, ExitCode = 0 });
            }
            Assert.Equal(Stage.Failed, store.Get(j.Id).Stage);
            Assert.Throws<InvalidOperationException>(() => store.Approve(j.Id, Sha));
            Assert.Null(store.ClaimNext());
        }

        [Fact]
        public void KnownStoppedFailureDoesNotParkOtherLanesAndSurvivesRestart()
        {
            string failedId, nextId;
            using (var store = new JobStore(dir))
            {
                failedId = store.Create("unavailable-model", "task").Id;
                var claim = store.ClaimNext()!;
                nextId = store.Create("healthy-project", "independent task").Id;
                store.FailKnownStopped(claim.Id, claim.Lease!, "Execution failed (verified stopped).");
                var failed = store.Get(failedId);
                Assert.Equal(Stage.Failed, failed.Stage);
                Assert.Null(failed.Lease);
                Assert.Null(failed.VerifiedSha);
                var receipt = Assert.Single(failed.History);
                Assert.Equal(claim.Lease, receipt.ExecutionId);
                Assert.Equal(RunOutcome.Unmeasured, receipt.Outcome);
                var measured = Assert.Single(store.PerformanceRuns(new PerformanceQuery { Role = Stage.Plan, ToUtc = DateTimeOffset.UtcNow.AddMinutes(1) }).Rows);
                Assert.Equal(RunOutcome.Unmeasured, measured.Outcome);
                Assert.Null(measured.ElapsedMilliseconds);
                Assert.Null(measured.PromptTokens);
                Assert.Null(measured.CompletionTokens);
                Assert.False(receipt.Result.Success);
            }
            using (var store = new JobStore(dir))
            {
                Assert.Equal(Stage.Failed, store.Get(failedId).Stage);
                var next = store.ClaimNext()!;
                Assert.Equal(nextId, next.Id);
                // Uncertain exit still parks globally; the new path must not weaken this.
                store.Interrupt(next.Id, next.Lease!, "Uncertain ownership.");
                store.Create("third", "must not run");
                Assert.Null(store.ClaimNext());
            }
        }

        [Fact]
        public void KnownStoppedFailureRespectsCancelAndExactLease()
        {
            using var store = new JobStore(dir);
            var job = store.Create("p", "task");
            var claim = store.ClaimNext()!;
            store.Cancel(job.Id);
            Assert.Throws<InvalidOperationException>(() => store.FailKnownStopped(job.Id, "wrong", "never publish"));
            Assert.Equal(claim.Lease, store.Get(job.Id).Lease);
            store.FailKnownStopped(job.Id, claim.Lease!, "must not publish after cancel");
            var cancelled = store.Get(job.Id);
            Assert.Equal(Stage.Cancelled, cancelled.Stage);
            Assert.Null(cancelled.Lease);
            var receipt = Assert.Single(cancelled.History);
            Assert.Equal(RunOutcome.Cancelled, receipt.Outcome);
            Assert.DoesNotContain("must not publish", receipt.Result.Detail);
            Assert.Throws<InvalidOperationException>(() => store.FailKnownStopped(job.Id, claim.Lease!, "stale"));
        }

        [Fact]
        public void KnownStoppedQaFailureDoesNotRetryOrQualifyCandidate()
        {
            using var store = new JobStore(dir);
            var job = store.Create("p", "task");
            var p = store.ClaimNext()!;
            store.Finish(job.Id,p.Lease!,new StageResult { Success = true });
            var d = store.ClaimNext()!;
            store.Finish(job.Id,d.Lease!,new StageResult { Success = true, CandidateSha = Sha });
            var qa = store.ClaimNext()!;
            store.FailKnownStopped(job.Id,qa.Lease!,"Worker exited with invalid evidence.");
            var failed=store.Get(job.Id);
            Assert.Equal(Stage.Failed,failed.Stage);
            Assert.Null(failed.VerifiedSha);
            Assert.Equal(Sha,failed.CandidateSha); // preserve diagnostic candidate, not release authority
            Assert.Equal(1,failed.Attempts);
            Assert.Null(store.ClaimNext());
            Assert.Throws<InvalidOperationException>(()=>store.Approve(job.Id,Sha));
        }

        [Fact]
        public void KnownStoppedFailureCannotMaskPersistenceFault()
        {
            using var store = new JobStore(dir);
            var job = store.Create("p","task");
            var claim=store.ClaimNext()!;
            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource=Path.Combine(dir,"jobs.db"),Pooling=false };
            using(var connection=new Microsoft.Data.Sqlite.SqliteConnection(cs.ConnectionString))
            {
                connection.Open();
                using var cmd=connection.CreateCommand();
                cmd.CommandText="CREATE TRIGGER deny_failure BEFORE UPDATE ON swarm_jobs BEGIN SELECT RAISE(ABORT,'synthetic persistence failure'); END";
                cmd.ExecuteNonQuery();
            }
            Assert.ThrowsAny<Exception>(()=>store.FailKnownStopped(job.Id,claim.Lease!,"known stopped"));
            Assert.Throws<InvalidOperationException>(()=>store.ClaimNext());
            Assert.Throws<InvalidOperationException>(()=>store.Get(job.Id));
        }
        [Fact]
        public void OwnerMustAcknowledgeInterruptedExecutionBeforeRetiring()
        {
            using var store = new JobStore(dir);
            var j = store.Create("p", "task");
            var claim = store.ClaimNext()!;
            store.Interrupt(j.Id, claim.Lease!, "Uncertain exit.");
            Assert.Throws<InvalidOperationException>(() => store.RetireInterrupted(j.Id, false));
            Assert.Equal(Stage.Interrupted, store.Get(j.Id).Stage);
            store.RetireInterrupted(j.Id, true);
            Assert.Equal(Stage.Cancelled, store.Get(j.Id).Stage);
        }

        [Fact]
        public void InputIsBoundedAndIdsCannotBePathTraversal()
        {
            using var store = new JobStore(dir);
            Assert.Throws<ArgumentException>(() => store.Create("../other", "task"));
            Assert.Throws<ArgumentException>(() => store.Create("p", " "));
            Assert.Throws<ArgumentException>(() => store.Get("../hello"));
        }
    }
}
