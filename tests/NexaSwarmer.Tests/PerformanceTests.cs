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
        public void CachedReadsNeverReturnMutableRowsOrStaleGeneration()
        {
            string root=Path.Combine(Path.GetTempPath(),"swarm-cache-"+Guid.NewGuid().ToString("N"));
            try {
                var q=new PerformanceQuery{FromUtc=Now.AddDays(-1),ToUtc=Now.AddHours(1),Role=Stage.Plan};
                using(var store=new JobStore(root)){
                    store.Create("p","first");
                    var lease=store.ClaimNext()!;
                    store.Finish(lease.Id,lease.Lease!,new StageResult{Success=true,RoleModel="first"});
                    var first=Assert.Single(store.PerformanceRuns(q).Rows);
                    first.ConfiguredModel="mutated";
                    Assert.Equal("first",Assert.Single(store.PerformanceRuns(q).Rows).ConfiguredModel);
                    Assert.Equal(1,Assert.Single(store.PerformanceSummary(q).Groups).Passed);
                    store.Create("other","second");
                    var next=store.ClaimNext()!;
                    if(next.Id==lease.Id){
                        store.Finish(next.Id,next.Lease!,new StageResult{Success=false});
                        next=store.ClaimNext()!;
                    }
                    store.Finish(next.Id,next.Lease!,new StageResult{Success=false,RoleModel="second"});
                    Assert.Equal(2,store.PerformanceRuns(q).MatchedCount);
                    q.ProjectId="other";
                    Assert.Equal("second",Assert.Single(store.PerformanceRuns(q).Rows).ConfiguredModel);
                    q.ProjectId=null; q.Limit=1; q.Offset=1;
                    Assert.Single(store.PerformanceRuns(q).Rows);
                }
                using(var store=new JobStore(root)){
                    q.Offset=0; q.Limit=100;
                    Assert.Equal(2,store.PerformanceRuns(q).MatchedCount);
                }
            } finally { if(Directory.Exists(root)) Directory.Delete(root,true); }
        }

        // Explicit opt-in. Both baseline and candidate execute this identical harness.
        [Fact]
        public void SyntheticLargeHistoryBenchmark()
        {
            var report=Environment.GetEnvironmentVariable("NEXASWARMER_HISTORY_BENCHMARK");
            if(string.IsNullOrWhiteSpace(report)) return;
            var records=new List<object>();
            var reference=new DateTimeOffset(2027,1,2,0,0,0,TimeSpan.Zero);
            foreach(int count in new[]{1000,10000})
            {
                string root=Path.Combine(Path.GetTempPath(),"swarm-bench-"+Guid.NewGuid().ToString("N"));
                try {
                    using(var seed=new JobStore(root)){}
                    using(var conn=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.Combine(root,"jobs.db"),Pooling=false}.ConnectionString)){
                        conn.Open(); using var txn=conn.BeginTransaction(); using var cmd=conn.CreateCommand();
                        cmd.Transaction=txn; cmd.CommandText="INSERT INTO swarm_jobs(id,payload) VALUES(@id,@p)";
                        var id=cmd.Parameters.Add("@id",Microsoft.Data.Sqlite.SqliteType.Text);
                        var payload=cmd.Parameters.Add("@p",Microsoft.Data.Sqlite.SqliteType.Text);
                        for(int i=0;i<count;i++){
                            var j=Job(Event(Stage.Plan,true),Event(Stage.Develop,true,B),Event(Stage.Test,true,B),Event(Stage.Review,true,B));
                            j.Id=(i+1).ToString("x32");j.ProjectId="p"+(i%10); j.Goal="synthetic requirement "+i+" "+new string('x',512);
                            j.CreatedUtc=reference.AddMinutes(-i-1);j.UpdatedUtc=j.CreatedUtc;
                            for(int h=0;h<j.History.Count;h++){var e=j.History[h];e.ExecutionId=(i*4+h+1).ToString("x32");e.AtUtc=j.CreatedUtc;e.Result.Detail=new string('x',2048);}
                            id.Value=j.Id;payload.Value=System.Text.Json.JsonSerializer.Serialize(j,JobStore.Json);cmd.ExecuteNonQuery();
                        }
                        txn.Commit();
                    }
                    var sw=System.Diagnostics.Stopwatch.StartNew();
                    using var store=new JobStore(root); var startup=sw.Elapsed.TotalMilliseconds;
                    var q=Query();q.Limit=50;q.FromUtc=reference.AddDays(-30);q.ToUtc=reference.AddMinutes(5);
                    // warm JIT with a distinct filter, then measure cold/repeated user-facing query pair.
                    var warm=Query();warm.ProjectId="p1";warm.FromUtc=q.FromUtc;warm.ToUtc=q.ToUtc;store.PerformanceRuns(warm);
                    double Measure(Action a){var watch=System.Diagnostics.Stopwatch.StartNew();a();return watch.Elapsed.TotalMilliseconds;}
                    PerformanceSummaryPage? initialSummary=null;PerformanceRunsPage? initialRuns=null;JobPage? initialPage=null;
                    var cold=Measure(()=>{initialSummary=store.PerformanceSummary(q);Assert.Equal(count*4,initialSummary.MatchedCount);});
                    var repeated=new List<double>();var pages=new List<double>();
                    for(int k=0;k<8;k++){
                        q.Offset=k*50;
                        repeated.Add(Measure(()=>{var r=store.PerformanceRuns(q);Assert.Equal(count*4,r.MatchedCount);if(k==0)initialRuns=r;}));
                        pages.Add(Measure(()=>{var r=store.ListPage(k*10,50,"p1",search:"synthetic");Assert.Equal(count/10,r.Total);if(k==0)initialPage=r;}));
                    }
                    var writers=new List<double>();var readers=new List<double>();
                    for(int k=0;k<4;k++){
                        q.ProjectId="p"+k; q.Offset=0;
                        using var started=new System.Threading.ManualResetEventSlim();
                        var reader=System.Threading.Tasks.Task.Run(()=>{started.Set();return Measure(()=>store.PerformanceSummary(q));});
                        started.Wait();
                        writers.Add(Measure(()=>store.Create("pending","write during read")));
                        readers.Add(reader.GetAwaiter().GetResult());
                    }
                    using var digest=System.Security.Cryptography.SHA256.Create();
                    string Hash(object o)=>Convert.ToBase64String(digest.ComputeHash(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(o,JobStore.Json))));
                    records.Add(new{count,startup,cold,repeated,pages,writers,readers,summaryHash=Hash(initialSummary!),runsHash=Hash(initialRuns!),jobsHash=Hash(initialPage!.Jobs)});
                } finally {if(Directory.Exists(root))Directory.Delete(root,true);}
            }
            File.WriteAllText(report,System.Text.Json.JsonSerializer.Serialize(records,JobStore.Json));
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
