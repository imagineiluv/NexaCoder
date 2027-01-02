using System;
using System.IO;
using System.Linq;
using NexaSwarmer.Core;
using Xunit;
namespace NexaSwarmer.Tests
{
    public sealed class WorkflowScheduleTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "swarm-dag-test-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
        static WorkflowNode Node(string id, params string[] dependencies) => new WorkflowNode
        {
            Id=id, ProjectId=id, Goal="goal", ProfileRevision="profile", RequiresQaPlan=true,
            Dependencies=dependencies.Select(x=>new WorkflowDependency{NodeId=x, Kind=WorkflowDependencyKind.OrderOnly}).ToList()
        };
        static SaveWorkflowTemplateRequest Draft(params WorkflowNode[] nodes) => new SaveWorkflowTemplateRequest { Name="test", Nodes=nodes.ToList() };
        [Fact] public void WorkflowOccurrencePreservesOwnerProvenanceAndModelSnapshotAfterRestart()
        {
            string id;
            using(var store=new JobStore(root))
            {
                var node=Node("a");node.ConfiguredModels=new System.Collections.Generic.Dictionary<Stage,string>{{Stage.Plan,"glm-5.2"},{Stage.Review,"Muse-Glimmer"}};
                var draft=Draft(node);draft.Provenance=RunProvenance.Synthetic;
                var template=store.SaveTemplate(draft);
                var o=store.RunTemplate(new RunWorkflowTemplateRequest{TemplateId=template.Id,Revision=template.Revision,RequestId=Guid.NewGuid().ToString("N"),Confirmed=true});
                id=o.NodeJobs["a"];
                Assert.Equal(RunProvenance.Synthetic,store.Get(id).Provenance);
                Assert.Equal("Muse-Glimmer",store.Get(id).ConfiguredModels![Stage.Review]);
            }
            using var restored=new JobStore(root);
            Assert.Equal(RunProvenance.Synthetic,restored.Get(id).Provenance);
            Assert.Equal("glm-5.2",restored.Get(id).ConfiguredModels![Stage.Plan]);
        }
        [Fact] public void OccurrenceInsertFailureRollsBackEveryJobAndCursor()
        {
            var start=new DateTimeOffset(2027,1,1,0,0,0,TimeSpan.Zero);
            using(var store=new JobStore(root))
            {
                var t=store.SaveTemplate(Draft(Node("a"),Node("b","a")));
                store.CreateSchedule(new CreateWorkflowScheduleRequest{TemplateId=t.Id,Revision=t.Revision,StartUtc=start,IntervalMinutes=5,MaxOccurrences=2,Confirmed=true});
                Db("CREATE TRIGGER fail_second BEFORE INSERT ON swarm_jobs WHEN json_extract(NEW.payload,'$.workflowNodeId')='b' BEGIN SELECT RAISE(ABORT,'fault injection'); END");
                Assert.ThrowsAny<Exception>(()=>store.MaterializeDue(start,_=>null));
                Assert.Throws<InvalidOperationException>(()=>store.List());
            }
            Db("DROP TRIGGER fail_second");
            using var reopened=new JobStore(root);
            Assert.Empty(reopened.List());Assert.Empty(reopened.Occurrences());
            Assert.Equal(0,reopened.Schedules().Single().NextSequence);
            reopened.MaterializeDue(start,_=>null);
            Assert.Equal(2,reopened.List().Count);
            Assert.Single(reopened.Occurrences());
        }
        [Fact] public void SchemaOneMigrationRetainsExistingJobAndSchemaTwoLossFailsClosed()
        {
            string id;
            using(var old=new JobStore(root))id=old.Create("legacy","goal").Id;
            // Simulate the exact V2 shape using only an owned fixture DB.
            Db("DROP TABLE swarm_workflows; UPDATE swarm_metadata SET value='1' WHERE name='schema';");
            using(var migrated=new JobStore(root))Assert.Equal("goal",migrated.Get(id).Goal);
            Db("DROP TABLE swarm_workflows");
            Assert.Throws<InvalidDataException>(()=>{using var ignored=new JobStore(root);});
        }
        [Fact] public void RejectionAndExplicitResumeAfterFailedOccurrence()
        {
            using var store=new JobStore(root);
            var t=store.SaveTemplate(Draft(Node("a"),Node("b","a")));
            var start=new DateTimeOffset(2027,1,1,0,0,0,TimeSpan.Zero);
            var s=store.CreateSchedule(new CreateWorkflowScheduleRequest{TemplateId=t.Id,Revision=t.Revision,StartUtc=start,IntervalMinutes=5,MaxOccurrences=3,Confirmed=true});
            store.MaterializeDue(start,_=>null);
            var claim=store.ClaimNext(1,null,_=>new WorkflowAdmission{Allowed=true})!;
            store.Finish(claim.Id,claim.Lease!,new StageResult{Success=false});
            Assert.Null(store.ClaimNext(1,null,_=>new WorkflowAdmission{Allowed=true}));
            store.MaterializeDue(start.AddMinutes(5),_=>null);
            var paused=store.Schedules().Single();Assert.False(paused.Enabled);
            var enable=new SetWorkflowScheduleEnabledRequest{ExpectedVersion=paused.Version,Enabled=true,Confirmed=true};
            Assert.Throws<InvalidOperationException>(()=>store.SetScheduleEnabled(s.Id,enable));
            store.Cancel(store.Occurrences().Single().NodeJobs["b"]);
            Assert.True(store.SetScheduleEnabled(s.Id,enable).Enabled);
            store.MaterializeDue(start.AddMinutes(5),_=>null);
            Assert.Equal(2,store.Occurrences().Count);
        }
        [Fact] public void IntegratedDependencyNeedsPinnedBaseAndExactApprovedPredecessor()
        {
            using var store=new JobStore(root);
            var b=Node("b","a");b.Dependencies[0].Kind=WorkflowDependencyKind.RequiresIntegratedCandidate;
            var t=store.SaveTemplate(Draft(Node("a"),b));
            var o=store.RunTemplate(new RunWorkflowTemplateRequest{TemplateId=t.Id,Revision=t.Revision,RequestId=Guid.NewGuid().ToString("N"),Confirmed=true});
            const string sha="0123456789012345678901234567890123456789";
            WorkflowAdmission Yes(Job j)=>new WorkflowAdmission{Allowed=true};
            var p=store.ClaimNext(1,null,Yes)!;Assert.Equal(o.NodeJobs["a"],p.Id);
            store.Finish(p.Id,p.Lease!,new StageResult{Success=true});
            var q=store.ClaimNext(1,null,Yes)!;store.Finish(q.Id,q.Lease!,new StageResult{Success=true});
            var d=store.ClaimNext(1,null,Yes)!;store.Finish(d.Id,d.Lease!,new StageResult{Success=true,CandidateSha=sha});
            var test=store.ClaimNext(1,null,Yes)!;store.Finish(test.Id,test.Lease!,new StageResult{Success=true,CandidateSha=sha,Tests=1,ExitCode=0,EvidencePath="qa",EvidenceSha256=new string('a',64)});
            var rev=store.ClaimNext(1,null,Yes)!;store.Finish(rev.Id,rev.Lease!,new StageResult{Success=true,CandidateSha=sha});
            Assert.Null(store.ClaimNext(1,null,Yes));
            store.Approve(rev.Id,sha);
            Assert.Null(store.ClaimNext(1,null,Yes));
            var next=store.ClaimNext(1,null,_=>new WorkflowAdmission{Allowed=true,RequiredBaseSha=sha})!;
            Assert.Equal(o.NodeJobs["b"],next.Id);Assert.Equal(sha,next.RequiredBaseSha);Assert.Equal(new[]{sha},next.RequiredAncestorShas);
        }
        void Db(string sql)
        {
            var cs=new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.Combine(root,"jobs.db"),Pooling=false};
            using var connection=new Microsoft.Data.Sqlite.SqliteConnection(cs.ConnectionString);connection.Open();
            using var command=connection.CreateCommand();command.CommandText=sql;command.ExecuteNonQuery();
        }


        [Fact] public void RejectsCyclesBeforeCreatingAnyTemplate()
        {
            using var store=new JobStore(root);
            Assert.Throws<ArgumentException>(()=>store.SaveTemplate(Draft(Node("a","b"),Node("b","a"))));
            Assert.Empty(store.Templates());
        }
        [Fact] public void IdempotentOccurrenceAndBlockedDependencySurviveRestart()
        {
            string id;
            var requestId=Guid.NewGuid().ToString("N");
            using(var store=new JobStore(root))
            {
                var t=store.SaveTemplate(Draft(Node("a"),Node("b","a")));
                var request=new RunWorkflowTemplateRequest{TemplateId=t.Id,Revision=t.Revision,RequestId=requestId,Confirmed=true};
                Assert.Empty(store.ListPage(0,compact:true).Jobs);
                var first=store.RunTemplate(request);
                Assert.Equal(2,store.ListPage(0,compact:true).AllTotal);
                Assert.Equal(first.Id,store.RunTemplate(request).Id);
                Assert.Equal(2,store.List().Count);
                id=first.Id;
                var claim=store.ClaimNext(4, p=>@"C:\repo-"+p, _=>new WorkflowAdmission { Allowed=true })!;
                Assert.Equal(first.NodeJobs["a"],claim.Id);
                Assert.Null(store.ClaimNext(4,p=>@"C:\repo-"+p,_=>new WorkflowAdmission{Allowed=true}));
            }
            using var reopened=new JobStore(root);
            Assert.Equal(2,reopened.Occurrence(id).NodeJobs.Count);
            Assert.Contains(reopened.List(), j=>j.Stage==Stage.Interrupted);
            Assert.Null(reopened.ClaimNext());
        }
        [Fact] public void ScheduleSlotsSkipBusyAndDoNotReplayOnClockRollback()
        {
            using var store=new JobStore(root);
            var t=store.SaveTemplate(Draft(Node("a")));
            var start=new DateTimeOffset(2027,1,1,0,0,0,TimeSpan.Zero);
            var s=store.CreateSchedule(new CreateWorkflowScheduleRequest { TemplateId=t.Id,Revision=t.Revision,StartUtc=start,IntervalMinutes=5,MaxOccurrences=3,GraceMinutes=1,Confirmed=true });
            store.MaterializeDue(start, _=>null);
            store.MaterializeDue(start.AddMinutes(5),_=>null);
            store.MaterializeDue(start.AddMinutes(5),_=>null);
            store.MaterializeDue(start,_=>null);
            Assert.Equal(2,store.Occurrences().Count);
            Assert.Single(store.List());
            Assert.Equal(2,store.Schedules().Single().NextSequence);
        }
    }
}


