using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NexaSwarmer.Core;
using Xunit;

namespace NexaSwarmer.Tests
{
    public sealed class PerformanceTests
    {
        static readonly string A = new string('a',40), B = new string('b',40);
        static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
        static StageEvent Event(Stage s, bool pass, string? sha = null, long? ms = 20, long? p = 10, long? c = 5) =>
            new StageEvent { Stage=s, ExecutionId=Guid.NewGuid().ToString("N"), AtUtc=Now.AddMinutes(-1),
                Result=new StageResult { Success=pass, CandidateSha=sha, ElapsedMilliseconds=ms, PromptTokens=p, CompletionTokens=c, RoleModel="fake-observed", Tests=s==Stage.Test?2:0, ExitCode=s==Stage.Test?0:(int?)null, EvidencePath=s==Stage.Test?"manifest.json":null, EvidenceSha256=s==Stage.Test?new string((char)100,64):null } };
        static Job Job(params StageEvent[] events) => new Job {
            Id=Guid.NewGuid().ToString("N"), ProjectId="p", CreatedUtc=Now.AddMinutes(-2), UpdatedUtc=Now.AddMinutes(-1),
            ProfileRevision=new string('c',64), Provenance=RunProvenance.Synthetic, Stage=Stage.Approved,
            CandidateSha=B, VerifiedSha=B, History=events.ToList(), ConfiguredModels=new Dictionary<Stage,string>{{Stage.Develop,"model-A"}} };
        static PerformanceQuery Query(Stage? role=null) => new PerformanceQuery {Role=role, FromUtc=Now.AddDays(-1), ToUtc=Now.AddMinutes(1)};

        [Fact]
        public void RepeatedQaWithinOneGenerationIsAmbiguous()
        {
            var job=Job(Event(Stage.Develop,true,B),Event(Stage.Test,true,B),Event(Stage.Test,false,B));
            var g=Assert.Single(PerformanceProjection.Summary(new[]{job},Query(Stage.Develop)).Groups);
            Assert.Equal(0,g.FirstQaPassed); Assert.Equal(0,g.FirstQaFailed);
            Assert.Equal(0,g.FinalQaPassed); Assert.Equal(0,g.FinalQaFailed);
        }

        [Fact]
        public void SampleCapAndProvenanceAreExplicitAndPagingStable()
        {
            var jobs=Enumerable.Range(0,5001).Select(i=>Job(Event(Stage.Plan,true))).ToArray();
            var q=Query(Stage.Plan);q.Limit=1;
            var first=PerformanceProjection.Runs(jobs,q);
            Assert.Equal(5001,first.MatchedCount);Assert.Equal(5000,first.SampleCount);Assert.True(first.Truncated);
            q.Offset=1;var second=PerformanceProjection.Runs(jobs,q);
            Assert.NotEqual(first.Rows[0].JobId,second.Rows[0].JobId);
            q.Provenance=RunProvenance.OperationalDeclared;
            Assert.Empty(PerformanceProjection.Runs(jobs,q).Rows);
        }

        [Fact]
        public void CountsDistinctOwnedRunsAndQaGenerationsWithNullableMeasurements()
        {
            var first=Event(Stage.Develop,true,A,10,10,null);
            var last=Event(Stage.Develop,true,B,30,null,null);
            var job=Job(first,Event(Stage.Test,false,A),last,Event(Stage.Test,true,B));
            var summary=PerformanceProjection.Summary(new[]{job},Query(Stage.Develop));
            var g=Assert.Single(summary.Groups);
            Assert.Equal(2,g.Passed); Assert.Equal(1,g.TokenPartial); Assert.Equal(0,g.TokenMeasured);
            Assert.Equal(10L,g.PromptTokens); Assert.Null(g.CompletionTokens);
            Assert.Equal(20d,g.MedianMilliseconds); Assert.Equal(30d,g.P95Milliseconds);
            Assert.Equal(1,g.FirstQaFailed); Assert.Equal(1,g.FinalQaPassed);
            Assert.Equal("model-A",g.ConfiguredModel);
            Assert.Equal(RunProvenance.Synthetic,g.Provenance);
        }

        [Fact]
        public void DuplicateAndMismatchedQaNeverCountAsQualifiedOutcome()
        {
            var first=Event(Stage.Develop,true,A);
            var job=Job(first,Event(Stage.Test,true,B),first);
            var g=Assert.Single(PerformanceProjection.Summary(new[]{job},Query(Stage.Develop)).Groups);
            Assert.Equal(0,g.Passed); Assert.Equal(1,g.Unmeasured);
            Assert.Equal(0,g.FirstQaPassed); Assert.Equal(0,g.FinalQaPassed);
        }

        [Fact]
        public void StoreRecordsOwnedCancellationAndRestartInterruptionOnlyOnce()
        {
            string root=Path.Combine(Path.GetTempPath(),"swarm-perf-"+Guid.NewGuid().ToString("N"));
            try {
                using(var store=new JobStore(root)){
                    var a=store.Create("p","first",null,false,RunProvenance.OperationalDeclared,new Dictionary<Stage,string>{{Stage.Plan,"model-A"}});
                    var claim=store.ClaimNext()!;
                    store.Cancel(a.Id);
                    store.Finish(a.Id,claim.Lease!,new StageResult{Success=true});
                    store.Create("p","second"); store.ClaimNext();
                }
                using(var store=new JobStore(root)){
                    var q=new PerformanceQuery {Role=Stage.Plan,FromUtc=Now.AddDays(-1),ToUtc=Now.AddHours(1)};
                    var rows=store.PerformanceRuns(q).Rows;
                    Assert.Equal(2,rows.Length);
                    Assert.Single(rows.Where(x=>x.Outcome==RunOutcome.Cancelled));
                    Assert.Single(rows.Where(x=>x.Outcome==RunOutcome.Interrupted));
                    Assert.All(rows,x=>Assert.NotNull(x.ExecutionId));
                }
            } finally { if(Directory.Exists(root)) Directory.Delete(root,true); }
        }

        [Fact]
        public void BoundsPagingAndDoesNotExposeLegacyModelOrTokenFieldsForInterrupted()
        {
            var e=Event(Stage.Develop,false,A); e.Outcome=RunOutcome.Interrupted;
            var job=Job(e); job.ConfiguredModels=null;
            var q=Query(); q.Limit=1;
            var row=Assert.Single(PerformanceProjection.Runs(new[]{job},q).Rows);
            Assert.Null(row.ConfiguredModel); Assert.Null(row.PromptTokens);
            Assert.Equal(RunOutcome.Interrupted,row.Outcome);
            q.Limit=101; Assert.Throws<ArgumentException>(()=>PerformanceProjection.Runs(new[]{job},q));
        }
    }
}
