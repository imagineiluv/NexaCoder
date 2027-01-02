using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class TestBenchMcpTests
    {
        [Fact]
        public void ProfileSignalMergeIsIdempotentAndDeviceScoped()
        {
            var profile=new JsonObject {["schema"]="nexa-scenario/0.1",["id"]="spec-PLC1",
                ["links"]=new JsonArray(new JsonObject {["kind"]="mc3e",["signals"]=true,["address"]="127.0.0.1:5001"}),
                ["signals"]=new JsonObject {["A.start"]="M100",["A.large"]="M1000"},["memo"]="keep"};
            var draft=profile.DeepClone().AsObject();
            Assert.Null(SignalDraft.MergePreview.Compare(profile,draft).Json);
            draft["signals"]!["A.start"]="M200";
            draft["signals"]!["A.new"]="M201";
            var preview=SignalDraft.MergePreview.Compare(profile,draft);
            Assert.Null(preview.Problem);
            var result=JsonNode.Parse(preview.Json!)!.AsObject();
            Assert.Equal("M1000",(string?)result["signals"]!["A.large"]);
            Assert.Equal("M100",(string?)profile["signals"]!["A.start"]);
            Assert.Equal("keep",(string?)result["memo"]);
            Assert.Null(SignalDraft.MergePreview.Compare(result,draft).Json);
            draft["signals"]!["A.start"]="M1000";
            Assert.NotNull(SignalDraft.MergePreview.Compare(profile,draft).Problem);
            draft["id"]="spec-PLC2";
            Assert.Throws<InvalidDataException>(()=>SignalDraft.MergePreview.Compare(profile,draft));
        }

        [Fact]
        public void SignalLinksValidateExactAddressesActionsAndAssertionLines()
        {
            JsonObject Row(string sig,string address,string role,string value)=>new(){
                ["source"]="spec.pdf",["location"]="page 3",["signal"]=sig,["address"]=address,["relation"]=role,["value"]=value};
            var rows=new JsonArray(Row("REQ.START","M100","trigger","1"),Row("STATUS.READY","M200","reply","0"),
                Row("REQ.START","M100","trigger","1"));
            var profile=System.Text.Json.JsonSerializer.Serialize(new {
                signals=new Dictionary<string,string>{{"REQ.START","M100"},{"STATUS.READY","M200"}},
                scenarios=new[]{new {id="IMPORT-01",steps=new[]{new {sig="REQ.START",on=true,expect="REQ.START = 1"},
                    new {sig="STATUS.READY",on=false,expect="STATUS.READY = 0"}}}}});
            var graph=System.Text.Json.JsonSerializer.Serialize(new {
                metadata=new {extensions=new Dictionary<string,object>{{"nexa.plcemu",new {trigger=new {
                    tag="REQ",item="START",value="1",op="eq",on="write",source="client"}}}}},
                graph=new {nodes=new[]{new {id="reply",typeId="plc.write",properties=new {writes="STATUS.READY = 0"}}}}});
            string yaml="when: 'REQ.START = 1'\r\nthen: 'STATUS.READY = 0'\r\nclient:\n  - write: 'REQ.START = 1'\n  - wait: 'STATUS.READY = 0'";
            var links=SignalDraft.Trace(rows,profile,graph,yaml);
            Assert.Equal(3,links.Length);
            Assert.Equal(links[0].Step,links[2].Step);
            Assert.Equal("node:reply",links[1].WorkflowTarget);
            Assert.Equal(5,links[1].ClientLine);
            Assert.Throws<InvalidDataException>(()=>SignalDraft.Trace(rows,profile.Replace("M100","M1000"),graph,yaml));
            Assert.Throws<InvalidDataException>(()=>SignalDraft.Trace(rows,profile,graph.Replace(" = 0"," = 1"),yaml));
            Assert.Throws<InvalidDataException>(()=>SignalDraft.Trace(rows,profile,graph,yaml.Replace("wait","write")));
        }

        [Fact]
        public void SignalReviewLinksBothSourcesWithoutFlaggingAnotherDevice()
        {
            JsonObject Row(string source,string location,string device,string address)=>new(){
                ["source"]=source,["location"]=location,["device"]=device,["signal"]="Ready",["address"]=address,["raw"]="original "+address};
            var rows=new JsonArray(Row("map.xlsx","Sheet1!A4","A","D100"),Row("other.xlsx","Sheet2!B3","B","D100"),
                Row("spec.pdf","page 3","A","D200"));
            var problem=new JsonObject {["field"]="address",["code"]="conflict",["indices"]=new JsonArray(0,2)};
            var issues=new JsonArray(problem);
            var review=SignalDraft.Describe(rows,issues);
            Assert.Equal(new[]{0,2},review.Where(x=>x.Issues.Contains("conflict")).Select(x=>x.Index).ToArray());
            Assert.Empty(review[1].Issues);
            Assert.Equal("original D200",review[2].Raw);
            Assert.Equal("page 3",review[2].Location);
            problem["indices"]=new JsonArray(3);
            Assert.Throws<InvalidDataException>(()=>SignalDraft.Describe(rows,issues));
        }

        [Fact]
        public void TrialTimingChecksRoundAndKeepsOverlappingMeasurements()
        {
            var row=new JsonObject {["kind"]="Wait",["step"]=1,["atUs"]=500000L,["usedUs"]=900000L,
                ["result"]="Pass",["late"]=false,["missed"]=false};
            var data=new JsonObject {["schema"]="nexa-checkpoints/1",["scenario"]="test",["round"]=2,
                ["verdict"]="Pass",["positionChanged"]=false,["checkpoints"]=new JsonArray(row)};
            var trial=new EvidenceHistory.Attempt("test",2,"Pass",.5,1,null);
            Assert.Equal(900000L,Assert.Single(new TrialCheckpoints(data,trial).Points).Used);
            Assert.Throws<InvalidDataException>(()=>new TrialCheckpoints(data,trial with {Round=1}));
            row["atUs"]=800000L;
            Assert.Throws<InvalidDataException>(()=>new TrialCheckpoints(data,trial));
        }

        [Fact]
        public void DeviceTimingRejectsImpossibleCountsAndPercentiles()
        {
            var node=new JsonObject {["device"]="pc",["id"]="A",["kind"]="Processing",["count"]=1,
                ["meanUs"]=1000d,["medianUs"]=1000d,["p95Us"]=1000d,["maxUs"]=1000d};
            var data=new JsonObject {["scenario"]="test",["version"]="v1",["timed"]=1,["repetitions"]=1,
                ["rounds"]=new JsonArray(new JsonObject{["verdict"]="Pass",["elapsedUs"]=1000L}),["nodes"]=new JsonArray(node)};
            Assert.Equal(1d,Assert.Single(new CycleBreakdown(data).Entries).Mean);
            node["count"]=2;
            Assert.Throws<InvalidDataException>(()=>new CycleBreakdown(data));
            node["count"]=1;
            node["p95Us"]=1200d;
            Assert.Throws<InvalidDataException>(()=>new CycleBreakdown(data));
        }

        [Fact]
        public async Task CycleAdviceIsBoundToMeasuredEventsAndNeverEchoesModelText()
        {
            var row=new JsonObject {["id"]="private-job",["device"]="private-device",["kind"]="Communication",
                ["startUs"]=1200L,["endUs"]=5200L,["durationUs"]=4000L,["joinWaitUs"]=1000L,["readyDelayUs"]=0L,["onCriticalPath"]=true};
            var report=new CycleTimeline(new JsonObject {["elapsedUs"]=5200L,["verdict"]="Pass",["eligible"]=true,["timeline"]=new JsonArray(row)});
            ScriptedLlm Answer(string json)=>new ScriptedLlm().ThenAnswer(json.Replace((char)39,(char)34));
            var llm=Answer("[{'index':0,'factor':'Communication'}]");
            var result=await report.ReviewAsync(llm,default);
            Assert.Contains("private-job",result);
            Assert.Contains("4 ms",result);
            Assert.DoesNotContain("private-",System.Text.Json.JsonSerializer.Serialize(llm.Requests.Single().Messages));
            Assert.Contains("1 ms",await report.ReviewAsync(Answer("[{'index':0,'factor':'Join'}]"),default));
            foreach(string bad in new[]{"[{'index':1,'factor':'Join'}]","[{'index':0,'factor':'Retry'}]",
                "[{'index':0,'factor':'Ready'}]","[{'index':0,'factor':'Join','action':'remove interlock'}]"})
                await Assert.ThrowsAsync<InvalidDataException>(()=>report.ReviewAsync(Answer(bad),default));
        }

        [Fact]
        public async Task VersionSummaryCitesOnlyVisibleChangesAndOmitsPayloads()
        {
            var before="{ 'scenarios':[{'id':'a/b','steps':[{'text':'private','label':'stable'}]}]}".Replace((char)39,'"');
            var changes=JsonNode.Parse("[{'index':0,'path':'/hidden'},{'index':1,'path':'/scenarios/@a~1b/steps/0','category':'step'}]".Replace((char)39,'"'))!.AsArray();
            var review=new NexaCoder.Core.Files.VersionSummary(before,before.Replace("private","secret"),changes,new[]{1});
            Assert.Contains("text",review.Preview);
            foreach (var value in new[]{"private","secret","stable","hidden"}) Assert.DoesNotContain(value,review.Preview);
            var answer="[{ 'index':1,'summary':'단계 텍스트 확인' }]".Replace((char)39,'"');
            var model=new ScriptedLlm().ThenAnswer(answer).ThenAnswer(answer.Replace("1","0")).ThenAnswer(answer.Replace("1","5"));
            Assert.Equal(1,Assert.Single(await review.ReviewAsync(model,CancellationToken.None)).Index);
            for (int n=0;n<2;n++) await Assert.ThrowsAsync<InvalidDataException>(()=>review.ReviewAsync(model,CancellationToken.None));
        }

        [Fact]
        public void CycleReviewChecksFunctionalStatusAndRecomputesDelta()
        {
            JsonObject Stats(double time)=>new(){["source"]="synthetic",["version"]="v1",["functionalPass"]=true,["count"]=3,["timed"]=3,
                ["failed"]=0,["incomplete"]=0,["excluded"]=0,["cancelled"]=0,["medianUs"]=time};
            var report=new JsonObject {["baseline"]=Stats(1000),["candidate"]=Stats(800),["changePercent"]=-20d,["limitations"]=new JsonArray()};
            Assert.Contains("-20%",CycleReview.Describe(report));
            report["changePercent"]=-30d;
            Assert.Throws<InvalidDataException>(()=>CycleReview.Describe(report));
            report["changePercent"]=-20d;
            report["candidate"]!["functionalPass"]=false;
            Assert.Throws<InvalidDataException>(()=>CycleReview.Describe(report));
            report["limitations"]=new JsonArray("candidate_functional_failure");
            report["changePercent"]=null;
            Assert.Contains("비교 보류",CycleReview.Describe(report));
        }

        [Fact]
        public void LiveIntervalsPreserveMicrosecondsAndRejectReversedTimes()
        {
            var span=new JsonObject {["id"]="job1.zpl",["device"]="printer",["kind"]="Communication",["startUs"]=4L,["endUs"]=18L};
            var e=new JsonObject {["completed"]=new JsonArray(span)};
            Assert.Equal(new LabelCoverage.Interval("job1.zpl","printer","Communication",4,18),Assert.Single(LabelCoverage.ReadIntervals(e)));
            span["endUs"]=3L;
            Assert.Throws<InvalidDataException>(()=>LabelCoverage.ReadIntervals(e));
            Assert.Empty(LabelCoverage.ReadIntervals(new JsonObject()));
        }

        [Fact]
        public void Timeline_rejects_false_success_and_invalid_intervals()
        {
            var row=new JsonObject {["id"]="A",["device"]="PLC",["kind"]="Processing",["startUs"]=0L,
                ["endUs"]=5L,["durationUs"]=5L,["joinWaitUs"]=0L,["readyDelayUs"]=0L,["onCriticalPath"]=true};
            var data=new JsonObject {["elapsedUs"]=5L,["verdict"]="Timeout",["eligible"]=false,["timeline"]=new JsonArray(row)};
            Assert.False(new CycleTimeline(data).Eligible);
            data["eligible"]=true;
            Assert.Throws<InvalidDataException>(()=>new CycleTimeline(data));
            data["verdict"]="Pass";
            Assert.Equal(5L,new CycleTimeline(data).Rows.Single().End);
            row["joinWaitUs"]=1L;
            Assert.Throws<InvalidDataException>(()=>new CycleTimeline(data));
        }

        [Fact]
        public void Cycle_distribution_uses_nearest_rank_and_excludes_fast_failures()
        {
            EvidenceHistory.Attempt Trial(string verdict, double? seconds) => new("A",1,verdict,seconds,1,null);
            var missing = new[] { Trial("Pass", null), Trial("Fail", .01), Trial("Stopped", 0), Trial("NotRun", null) };
            Assert.Equal(new EvidenceHistory.Distribution(0,4,null,null,null,null), EvidenceHistory.Measure(missing));
            var samples = Enumerable.Range(1,20).Reverse().Select(i=>Trial("Pass",i));
            Assert.Equal(new EvidenceHistory.Distribution(20,4,10.5,10.5,19,20), EvidenceHistory.Measure(samples.Concat(missing)));
            Assert.Equal(2d, EvidenceHistory.Measure(samples.Reverse().Take(3)).Median);
        }

        [Fact]
        public void Evidence_review_preserves_failure_and_rejects_missing_rounds()
        {
            JsonObject Trial(int round,string verdict)=>new(){["scenario"]="A",["round"]=round,["verdict"]=verdict,["steps"]=1};
            var data=new JsonObject
            {
                ["schema"]="nexa-evidence/1",["profile"]="cell",["mode"]="local",["partial"]=true,["scenarioCount"]=1,
                ["failedAttempts"]=1,["retests"]=1,["containsRawPayload"]=false,
                ["nodes"]=new JsonObject{["total"]=4,["executed"]=3,["percent"]=75},
                ["branches"]=new JsonObject{["executed"]=0},
                ["trials"]=new JsonArray(Trial(1,"Fail"),Trial(2,"Pass"))
            };
            data["profileVersion"]="1.2.3";
            data["trials"]![0]!["group"]="Line A";
            var evidence=new EvidenceHistory(data);
            Assert.Contains("1.2.3",evidence.Heading);
            Assert.Equal("Line A",evidence.Trials[0].Group);
            Assert.Contains("3/4 (75%)",evidence.Summary);
            Assert.Contains("Branches unavailable",evidence.Summary);
            Assert.Equal(new[]{"Fail","Pass"},evidence.Trials.Select(t=>t.Verdict));
            data["trials"]![0]!["round"]=3;
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(data));
            data["trials"]![0]!["round"]=1;
            data["failedAttempts"]=0;
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(data));
        }
        [Fact]
        public void Evidence_review_rejects_contradictory_percent_complete_scope_and_time()
        {
            JsonObject Valid()=>new(){["schema"]="nexa-evidence/1",["profile"]="cell",["mode"]="local",["partial"]=true,["scenarioCount"]=1,
                ["failedAttempts"]=0,["retests"]=0,["containsRawPayload"]=false,
                ["nodes"]=new JsonObject{["total"]=4,["executed"]=3,["percent"]=75},
                ["branches"]=new JsonObject{["executed"]=0},
                ["trials"]=new JsonArray(new JsonObject{["scenario"]="A",["round"]=1,["verdict"]="Incomplete",["steps"]=3})};
            Assert.Contains("3/4 (75%)",new EvidenceHistory(Valid()).Summary);
            var mismatch=Valid();mismatch["nodes"]!["percent"]=100;
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(mismatch));
            var unknown=Valid();unknown["branches"]!["percent"]=100;
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(unknown));
            var complete=Valid();complete["partial"]=false;
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(complete));
            var incorrectTime=Valid();incorrectTime["averageSeconds"]=1;incorrectTime["maximumSeconds"]=0.5;
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(incorrectTime));
            var unmeasured=Valid();unmeasured["partial"]=false;unmeasured["nodes"]!["executed"]=4;unmeasured["nodes"]!["percent"]=100;
            unmeasured["trials"]![0]!["verdict"]="Pass";unmeasured["branches"]!["total"]=4;
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(unmeasured));
            var noRun=Valid();noRun["trials"]=new JsonArray(
                new JsonObject{["scenario"]="A",["round"]=0,["verdict"]="NotRun",["steps"]=0},
                new JsonObject{["scenario"]="A",["round"]=-1,["verdict"]="Pass",["steps"]=3});
            Assert.Throws<InvalidDataException>(()=>new EvidenceHistory(noRun));
        }
        [Fact]
        public void Process_package_roundtrip_rebinds_and_excludes_local_state()
        {
            var template = new JsonObject { ["id"]="cognex", ["version"]="1.0.0", ["runner"]="testbench.label.tcp" };
            var catalog = new JsonArray(template);
            var pin = new JsonObject { ["template"]="cognex", ["version"]="1.0.0" };
            var package = new JsonObject { ["schema"]="nexa-process-library/1", ["runner"]="testbench.label.tcp",
                ["templates"]=new JsonArray(pin,pin.DeepClone()) };
            var preview = new JsonObject { ["saved"]=false, ["executed"]=false, ["package"]=package, ["history"]="private" };
            var draft = TemplatePackage.Append("[]", package.ToJsonString(),catalog);
            Assert.Equal(10301,(int)draft[0]!["readerPort"]!);
            Assert.Equal(10302,(int)draft[1]!["readerPort"]!);
            draft[0]!["address"]="M3";
            draft[0]!["readerPort"]=10304;
            Assert.Equal("Cell5",(string?)TemplatePackage.NewBinding(draft,template)["name"]);
            draft[0]!["tag"]="PrivateSignal";
            Assert.Equal("Ready2",(string?)draft[1]!["tag"]);
            var json = draft.ToJsonString();
            preview["requestRevision"]=TemplatePackage.Digest(json);
            preview["catalogRevision"]=new string('a',64);
            preview["instances"]=new JsonArray(new JsonObject{["id"]="one",["profileJson"]="{\"id\":\"one\"}"},new JsonObject{["id"]="two",["profileJson"]="{\"id\":\"two\"}"});
            preview["previewRevision"]=TemplatePackage.Receipt(preview);
            Assert.True(JsonNode.DeepEquals(package,JsonNode.Parse(TemplatePackage.Export(json,preview))));
            Assert.Throws<InvalidDataException>(() => TemplatePackage.Append("[]",package.ToJsonString(),new JsonArray()));
            Assert.Throws<InvalidDataException>(() => TemplatePackage.Append("[]",package.ToJsonString().Replace("1.0.0","2.0.0"),catalog));
            Assert.Throws<InvalidDataException>(() => TemplatePackage.Export(json.Replace("cognex","combined"),preview));
            pin["password"]="secret";
            Assert.Throws<InvalidDataException>(() => TemplatePackage.Export(json,preview));
        }
        [Fact]
        public void Device_report_checks_identity_and_conflicts_before_approval()
        {
            var data=new JsonObject
            {
                ["valid"]=true, ["workflowValid"]=true, ["saved"]=false, ["executed"]=false,
                ["profileRevision"]="rev", ["mode"]="m", ["scenario"]="s", ["localRunEligible"]=true,
                ["blockers"]=new JsonArray(), ["links"]=new JsonArray(new JsonObject
                {
                    ["id"]="reader", ["protocol"]="tcp", ["role"]="Listen", ["localOnly"]=true, ["port"]="9100"
                }),
                ["devices"]=new JsonObject
                {
                    ["startPolicy"]="listeners-first", ["readyWhen"]="all-connected", ["conflicts"]=new JsonArray(),
                    ["startOrder"]=new JsonArray("reader","client"), ["disconnectOrder"]=new JsonArray("client","reader")
                }
            };
            var ready=ScenarioExecution.DeviceReport(data,"rev","m","s");
            Assert.True(ready.Eligible);
            Assert.Contains("9100",ready.Report);
            Assert.Contains("reader → client",ready.Report);
            Assert.Contains("client → reader",ready.Report);
            Assert.Throws<InvalidDataException>(()=>ScenarioExecution.DeviceReport(data,"other","m","s"));
            Assert.Throws<InvalidDataException>(()=>ScenarioExecution.DeviceReport(data,"rev","m","other"));
            data["devices"]!["conflicts"]!.AsArray().Add("duplicate-listener");
            var blocked=ScenarioExecution.DeviceReport(data,"rev","m","s");
            Assert.False(blocked.Eligible);
            Assert.Contains("duplicate-listener",blocked.Report);
        }

        [Fact]
        public void DeviceConflictSummaryDistinguishesOldServerFromZeroAndRejectsMissingDetails()
        {
            var report=new JsonObject();
            Assert.Null(ScenarioValidation.WithDevices(2,5,report).DeviceConflictCount);
            report["deviceConflictCount"]=0;
            report["deviceConflicts"]=new JsonArray();
            Assert.Equal(0,ScenarioValidation.WithDevices(2,5,report).DeviceConflictCount);
            report["deviceConflictCount"]=1;
            Assert.Throws<InvalidDataException>(()=>ScenarioValidation.WithDevices(2,5,report));
            report["deviceConflicts"]!.AsArray().Add("dual / T1 • duplicate-listener");
            Assert.Contains("dual / T1",ScenarioValidation.WithDevices(2,5,report).ToString());
        }

        static string Install(TempRepo pc, string folder = "apps/NexaCoder/dist", string name = "NexaTestBench.Console.exe")
        {
            var exe = pc.Write(folder + "/" + name, "fixture");
            pc.Write(folder + "/NexaTestBench.Mcp.v1", "NexaTestBench.Mcp.v1");
            return exe;
        }

        static McpServerOptions? Find(TempRepo pc, TempRepo repo, string? executable = null)
        {
            var config = new NexaConfig { TestBench = new TestBenchOptions { Executable = executable } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, Path.Combine(pc.Root, "apps", "NexaCoder", "dist"), Array.Empty<string>());
            return config.McpServers.TryGetValue("testbench", out var server) ? server : null;
        }

        [Fact]
        public void The_new_program_name_wins_and_the_old_one_still_works()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var old = Install(pc, name: "NexaTestBench.Cli.exe");
            Assert.Equal(old, Find(pc, repo)!.Command);
            Assert.Equal(old, Find(pc, repo, old)!.Command);

            // 옛것이 앱 바로 옆에 있어도 다른 폴더의 새것을 쓴다. 직접 고른 옛것은 바꾸지 않는다.
            var next = Install(pc, "apps/NexaTestBench");
            Assert.Equal(next, Find(pc, repo)!.Command);
            Assert.Equal(old, Find(pc, repo, old)!.Command);
        }

        [Fact]
        public void Another_program_name_is_refused()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var other = Install(pc, name: "NexaTestBench.exe");
            Assert.Null(Find(pc, repo));
            var server = Find(pc, repo, other)!;
            Assert.Null(server.Command);
            Assert.Contains("NexaTestBench.Console.exe", server.BuiltIn!.Missing);
        }

        [Fact]
        public void PlcWatchHistoryTracksEditsWithoutMixingSessionsOrChildVariables()
        {
            var history=new PlcDebugger.WatchHistory();
            var now=DateTimeOffset.UtcNow;
            PlcDebugger.Observation[] Read(int pause,int depth,int run,string value,string id="a")=>
                history.Observe(id,"Device",pause,new JsonObject {["workflow"]="test",["depth"]=depth,["run"]=run},
                    new[]{new PlcDebugger.Signal("$count",value),new PlcDebugger.Signal("Line.Ready",value)},now);
            Assert.Null(Read(1,0,10,"0")[0].Previous);
            Assert.True(Read(1,0,10,"1")[0].Changed);
            Assert.Equal("0",Read(1,0,10,"1")[0].Previous);
            var child=Read(2,1,11,"2");
            Assert.Null(child[0].Previous);
            Assert.Equal("1",child[1].Previous);
            Assert.Null(Read(3,1,12,"3")[0].Previous);
            var root=Read(4,0,10,"1");
            Assert.False(root[0].Changed);
            Assert.Equal("3",root[1].Previous);
            Assert.All(Read(1,0,10,"0","b"),o=>Assert.Null(o.Previous));
        }

        [Fact]
        public void PlcSelectorsUseOnlyLiteralSignalsAndCurrentPause()
        {
            var node="{ 'properties':{ 'tag':'Line','item':'Ready' }}".Replace((char)39,'"');
            Assert.Equal("Line.Ready",Assert.Single(PlcDebugger.WatchChoices(new[]{node,node,node.Replace("Line","{tag}"),
                node.Replace("Ready","A,B"),node.Replace("Line","A.B")})));
            var at=JsonNode.Parse("{'variables':{'count':'2'},'tags':{'Line.Ready':'0'}}".Replace((char)39,'"'));
            Assert.Empty(PlcDebugger.PausedSignals("running",at));
            Assert.Empty(PlcDebugger.PausedSignals("paused",null));
            var values=PlcDebugger.PausedSignals("paused",at);
            Assert.Equal(new[]{"$count","Line.Ready"},values.Select(v=>v.Key));
            Assert.Equal("0",values.Last().Value);
        }

        [Fact]
        public void QualityReviewPreservesRationaleAndExpiresOnScopeChanges()
        {
            using var pc=new TempRepo();
            var finding=new QualityReport.Finding("wait","warning",new[]{"A","B"},"cycle");
            QualityDecisions Scope(string text="draft",string spec="require",string library="child")=>
                new QualityDecisions(pc.Path_("records"),pc.Path_("root.workflow"),text,"req.json",spec,"child.workflow",library);
            Assert.Throws<ArgumentException>(()=>Scope().Record(finding,0,"  "));
            Scope().Record(finding,0,"Test-only timeout");
            Assert.True(Assert.Single(Scope().Read(finding)).Excepted);
            Assert.Empty(Scope("changed").Read(finding));
            Assert.Empty(Scope(spec:"changed").Read(finding));
            Assert.Empty(Scope(library:"changed").Read(finding));
            Assert.Empty(Scope().Read(finding with { Severity="error" }));
            Assert.Throws<IOException>(()=>Scope().Record(finding,0,"stale"));
            Scope().Record(finding,1,"Reopen");
            var history=Scope().Read(finding);
            Assert.Equal("Test-only timeout",history[0].Reason);
            Assert.False(history[1].Excepted);
            Assert.Equal("Reopen",history[1].Reason);
        }

        [Fact]
        public void WorkflowQualitySeparatesPersistingAndNewRulesWithoutClaimingPartialResultsAreFixed()
        {
            QualityReport Report(bool partial,params string[] rules)
            {
                var findings = new JsonArray();
                foreach (var rule in rules)
                    findings.Add(new JsonObject { ["rule"]=rule,["severity"]=rule=="PLC.EDGE"?"error":"review",["nodes"]=new JsonArray("a","b"),["reason"]="check" });
                return new QualityReport(new JsonObject { ["runner"]="plc",["executed"]=false,["saved"]=false,
                    ["findings"]=findings,["limits"]="static",["truncated"]=partial });
            }
            var before = Report(false,"PLC.TIMEOUT","PLC.WRITE_RACE");
            Assert.False(Report(true).ReviewProposal(before).Allowed);
            Assert.False(before.ReviewProposal(Report(true)).Allowed);
            Assert.Contains("PLC.TIMEOUT",Report(false).ReviewProposal(before).Summary);
            Assert.True(before.ReviewProposal(before).Allowed);
            var broken=Report(false,"PLC.EDGE");
            Assert.False(broken.ReviewProposal(before).Allowed);
            Assert.True(broken.ReviewProposal(broken).Allowed);
            Assert.True(Report(false,"PLC.JOIN").ReviewProposal(before).Allowed);
            var diff = Report(false,"PLC.WRITE_RACE","PLC.JOIN").Compare(before).ToArray();
            Assert.Equal(new[]{"Existing","New","No longer reported"},diff.Select(c=>c.State));
            Assert.Equal("PLC.TIMEOUT",diff.Last().Item.Rule);
            var unresolved=Report(true).Compare(before).ToArray();
            Assert.Equal(2,unresolved.Length);
            Assert.All(unresolved,c=>Assert.Equal("Not assessed (partial)",c.State));
            Assert.All(unresolved,c=>Assert.False(c.IsCurrent));
            Assert.Equal("Found",Assert.Single(Report(false,"PLC.JOIN").Compare(Report(true))).State);
        }

        [Fact]
        public void InterlockReviewRequiresBoundedVersionedRules()
        {
            using var repo = new TempRepo();
            string doc = "{\"schema\":\"nexa-interlocks/1\",\"workflow\":\"demo\",\"rules\":[{\"id\":\"I1\"}]}";
            var path = repo.Write("spec.json",doc);
            Assert.Equal(doc,QualityReport.ReadRequirements(path));
            File.WriteAllText(path,doc.Replace("/1","/2"));
            Assert.Throws<InvalidDataException>(()=>QualityReport.ReadRequirements(path));
            File.WriteAllText(path,new string('x',32769));
            Assert.Throws<IOException>(()=>QualityReport.ReadRequirements(path));
        }

        [Fact]
        public void NestedQualityFindingsResolveSelectedSourcesAndOnlyAcceptReviewedSaves()
        {
            using var repo = new TempRepo();
            string root = "{'nodes':[{'id':'invoke','typeId':'flow.call','properties':{'workflow':'station'}}]}".Replace((char)39,'"');
            string body = "{'metadata':{'id':'A','name':'Station'},'graph':{'nodes':[{'id':'loop','typeId':'flow.repeat','properties':{'workflow':'B'}}]}}".Replace((char)39,'"');
            string leaf = "{'metadata':{'id':'B'},'nodes':[{'id':'run'}]}".Replace((char)39,'"');
            string a = repo.Write("a.workflow",body), b = repo.Write("b.workflow",leaf);
            var library = new QualityLibrary(new[]{a,b});
            Assert.Equal((b,"run"),library.Resolve(root,"invoke/loop/run"));
            File.WriteAllText(b,leaf+" ");
            Assert.Throws<IOException>(()=>library.Verify());
            Assert.Throws<IOException>(()=>library.AfterSave(b,leaf));
            library.AfterSave(b,leaf+" ").Verify();
            File.WriteAllText(a,body+" ");
            Assert.Throws<IOException>(()=>library.AfterSave(b,leaf+" "));
        }

        [Theory]
        [InlineData("{'start':-1,'reason':'before'}")]
        [InlineData("{'start':5,'reason':'after'}")]
        [InlineData("{'start':1,'reason':'test','write':1}")]
        public async Task TraceRejectsOutOfScopePlans(string response)
        {
            var llm = new ScriptedLlm().ThenAnswer(response.Replace('\'','"'));
            await Assert.ThrowsAsync<InvalidDataException>(() => ScenarioTrace.PlanAsync(llm,4,"failure","items",default));
        }

        [Fact]
        public void BatchRenamePreflightsAllInputsRollsBackAndUndoes()
        {
            using var pc = new TempRepo();
            string one = pc.Write("one.xml","one");
            string two = pc.Write("two.workflow","two");
            string config = pc.Write("emulator.yaml","settings");
            var revisions = new[]{one,two,config}.ToDictionary(p => p,
                p => NexaCoder.Core.Files.BackupStore.HashBytes(File.ReadAllBytes(p)));
            var edits = new MapFileSet(revisions,pc.Path_("backups"));
            byte[] a = File.ReadAllBytes(one), b = File.ReadAllBytes(two);
            edits.Prepare(one,a,new byte[]{1,2});
            edits.Prepare(two,b,new byte[]{3,4});
            Assert.Throws<IOException>(() => edits.Commit(false,n =>
            {
                if (n == 1) throw new IOException("write failure");
            }));
            Assert.Equal(a,File.ReadAllBytes(one));
            Assert.Equal(b,File.ReadAllBytes(two));
            edits.Commit(false);
            Assert.Equal(new byte[]{1,2},File.ReadAllBytes(one));
            Assert.Equal(new byte[]{3,4},File.ReadAllBytes(two));
            edits.Commit(true);
            Assert.Equal(a,File.ReadAllBytes(one));
            Assert.Equal(b,File.ReadAllBytes(two));
            File.AppendAllText(config,"changed");
            Assert.Throws<IOException>(() => edits.Commit(false));
            Assert.Equal(a,File.ReadAllBytes(one));
            Assert.Equal(b,File.ReadAllBytes(two));
        }
        [Fact]
        public void MapInventoryRejectsAddedAndReplacedWorkflowsEvenFromEmptyFolder()
        {
            using var pc = new TempRepo();
            var folder = Path.GetDirectoryName(pc.Write("settings.yaml",""))!;
            MapRelocation.CheckInventory(folder,Array.Empty<string>());
            var first = pc.Write("first.workflow","{}");
            Assert.Throws<IOException>(() => MapRelocation.CheckInventory(folder,Array.Empty<string>()));
            MapRelocation.CheckInventory(folder,new[]{first});
            File.Move(first,pc.Path_("second.workflow"));
            Assert.Throws<IOException>(() => MapRelocation.CheckInventory(folder,new[]{first}));
        }

        [Fact]
        public void WordMapRelocationProtectsScopeAndRejectsChangedDependencies()
        {
            using var pc = new TempRepo();
            string xml = "<PLCDriver>\n<BlockMap><Block Name='A' HeadDevice='100' DeviceCode='D'/><Block Name='B' HeadDevice='1000' DeviceCode='D'/></BlockMap></PLCDriver>";
            string path = pc.Write("a.xml",xml.Replace("\n","\r\n"),new System.Text.UTF8Encoding(true));
            string other = pc.Write("b.xml",xml);
            string input = pc.Write("one.workflow","{}");
            var bytes = File.ReadAllBytes(path);
            string Hash(string text) => NexaCoder.Core.Files.BackupStore.HashBytes(System.Text.Encoding.UTF8.GetBytes(text)).ToLowerInvariant();
            string Fingerprint(string file) => NexaCoder.Core.Files.BackupStore.HashBytes(File.ReadAllBytes(file));
            var observed = new Dictionary<string,string>{{path,Fingerprint(path)},{input,Fingerprint(input)}};
            var move = new JsonObject { ["before"]="D100",["after"]="D200",["block"]="A",["points"]=1,
                ["sourceRevision"]=Hash(xml),["targetRevision"]=Hash(xml.Replace("'100'","'200'")),
                ["offset"]=xml.IndexOf("100",StringComparison.Ordinal),["original"]="100",["replacement"]="200",
                ["items"]=new JsonArray(),["conflicts"]=new JsonArray() };
            var report = new JsonObject { ["device"]="A",["move"]=move,["hits"]=new JsonArray(),["saved"]=false,["executed"]=false };
            MapRelocation Build() => new MapRelocation(path,observed,report,"A",pc.Path_("backups"));
            var edit = Build();
            edit.Commit(false);
            Assert.Contains("HeadDevice='200'",File.ReadAllText(path));
            Assert.Contains("HeadDevice='1000'",File.ReadAllText(path));
            Assert.Equal(xml,File.ReadAllText(other));
            edit.Commit(true);
            Assert.Equal(bytes,File.ReadAllBytes(path));
            File.AppendAllText(input," ");
            Assert.Throws<IOException>(() => edit.Commit(false));
            Assert.Equal(bytes,File.ReadAllBytes(path));
            move["offset"]=xml.LastIndexOf("1000",StringComparison.Ordinal);
            move["targetRevision"]=Hash(xml.Replace("1000","2000"));
            Assert.Throws<InvalidDataException>(() => Build());
        }

        [Fact]
        public void MapReviewSeparatesDynamicCallersAndMatchesExactNodeIds()
        {
            var report=new JsonObject {["hits"]=new JsonArray(new JsonObject {["kind"]="dynamic",["exact"]=false}),
                ["regression"]=new JsonObject {["guards"]=new JsonArray(),["fullSuite"]=false,["selection"]="unsafe:1"}};
            Assert.Null(MapRelocation.Regression(report).Selection);
            var candidate=new MapRelocation.Reference("root.workflow","root","n","possible call sub",false);
            Assert.Equal("검토 후보",candidate.Group);
            Assert.Equal("간접 호출",(candidate with {Exact=true,Kind="calls sub"}).Group);
            string graph=System.Text.Json.JsonSerializer.Serialize(new {nodes=new[]{new {id="n"},new {id="n2"}}});
            Assert.DoesNotContain("n2",MapRelocation.NodeSource(graph,"n"));
            Assert.Throws<InvalidDataException>(()=>MapRelocation.NodeSource(graph,"missing"));
        }

        [Fact]
        public void AddressPreviewChangesOnlyTheSelectedBindingAndRequiresTheSameRevision()
        {
            var json = "{'schema':'nexa-scenario/0.1','signals':{'Ready':'M100','Other':'M1000'},'scenarios':[{'id':'s','steps':[{'t':0,'from':'a','to':'b','sig':'Ready','text':'M100'}]}]}".Replace('\'','"');
            var graph = new NexaCoder.Core.Files.WorkflowGraph(json);
            var report = JsonNode.Parse("{'scope':'profile','saved':false,'executed':false,'impact':{'tag':'Ready','before':'M100','after':'M200','conflicts':[],'links':['plc'],'references':[{'mode':'test','scenario':'s','index':0,'kind':'Auto','reason':'sig'}]}}".Replace('\'','"'))!;
            report["profileRevision"] = NexaCoder.Core.Files.BackupStore.HashBytes(System.Text.Encoding.UTF8.GetBytes(json));
            var preview = SignalChange.Preview(graph,"Ready",report);
            Assert.Equal("M200",preview.Draft.AddressOf("Ready"));
            Assert.Equal("M100",graph.AddressOf("Ready"));
            Assert.Equal("M1000",preview.Draft.AddressOf("Other"));
            Assert.Equal(graph.Nodes[0].Json,preview.Draft.Nodes[0].Json);
            Assert.Equal("s",Assert.Single(preview.Tests));
            var use=Assert.Single(preview.Uses);
            Assert.Equal("직접 참조",use.Category);
            Assert.Contains("Ready",use.Source);
            report["impact"]!["references"]![0]!["index"]=7;
            Assert.Throws<InvalidDataException>(()=>SignalChange.Preview(graph,"Ready",report));
            report["impact"]!["references"]![0]!["index"]=0;
            Assert.Throws<InvalidDataException>(() => SignalChange.Preview(preview.Draft,"Ready",report));
            report["impact"]!["conflicts"] = new JsonArray("Alias");
            Assert.Throws<InvalidDataException>(() => SignalChange.Preview(graph,"Ready",report));
        }
        [Fact]
        public void RestoredLabelRunsAreScopedToPathRevisionAndPlanAndExcludePayloads()
        {
            using var pc = new TempRepo();
            var path = pc.Path_("profile.json");
            var cases = new JsonArray();
            foreach (var id in new[]{"normal","misread","timeout","no-read","reconnect"})
                cases.Add(new JsonObject { ["id"]=id,["fault"]=id,["expected"]="ok",["remaining"]=0,["path"]=new JsonArray("print","ok") });
            var plan = new JsonObject { ["cases"]=cases };
            LabelCoverage Load(string file,string profile = "private-input")
            {
                var restored = new LabelCoverage(profile,plan);
                restored.Restore(file,pc.Root);
                return restored;
            }
            var first = Load(path);
            var second = Load(path);
            JsonObject Result(string id,bool pass) => new JsonObject { ["id"]=id,["runId"]=Guid.NewGuid().ToString("N"),
                ["passed"]=pass,["actual"]="ok",["remaining"]=0,["path"]=new JsonArray("print","ok"),["raw"]="private-payload" };
            first.Record("normal",Result("normal",true));
            second.Record("timeout",Result("timeout",false));
            var next = Load(path);
            Assert.Equal(2,next.History.Count);
            Assert.Equal("timeout",Assert.Single(next.Pending(true)));
            next.Record("timeout",Result("timeout",true));
            Assert.Equal(3,Load(path).History.Count);
            Assert.Empty(Load(path).Pending(true));
            Assert.Empty(Load(pc.Path_("other.json")).History);
            Assert.Empty(Load(path,"revision-2").History);
            cases[0]!["fault"]="different";
            Assert.Empty(Load(path).History);
            foreach (var file in Directory.GetFiles(pc.Root,"*.json",SearchOption.AllDirectories))
                Assert.DoesNotContain("private",File.ReadAllText(file));
        }

        [Fact]
        public void StepCoverageShowsNotRunAndModifiedWithoutLoggingEvidenceOrExcludedSteps()
        {
            using var pc = new TempRepo();
            var file = pc.Path_("test.json");
            ScenarioCoverage Load(string mode) => new ScenarioCoverage(file,"private-profile",mode,"one",pc.Root);
            var progress = new ScenarioProgress("run","fail",null,new Dictionary<int,string>{{0,"Done"},{2,"Fail"},{3,"SKIP"}},"private-output")
                { Visible = new[]{0,2,3,4}, Modified = true, Evidence = "private-watch" };
            Load("line").Save(progress);
            var run = Assert.Single(Load("line").Read());
            new ScenarioCoverage(file,"abc\r\ndef","line","new",pc.Root).Save(progress);
            Assert.Single(new ScenarioCoverage(file,"abc\ndef","line","new",pc.Root).Read());
            Assert.Equal(1,run.Completed);
            Assert.True(run.Modified);
            Assert.Equal("Not run",run.Steps[4]);
            Assert.DoesNotContain(1,run.Steps.Keys);
            Assert.Empty(Load("other").Read());
            Assert.Throws<InvalidOperationException>(() => Load("line").Save(progress with { State = "paused" }));
            var record = Directory.GetFiles(pc.Root,"*.json",SearchOption.AllDirectories).First();
            Assert.DoesNotContain("private",File.ReadAllText(record));
            foreach (var saved in Directory.GetFiles(pc.Root,"*.json",SearchOption.AllDirectories)) File.AppendAllText(saved," ");
            Assert.Throws<InvalidDataException>(() => Load("line").Read());
        }

        [Fact]
        public async Task LabelSuggestionOnlySelectsKnownCasesAndPreservesPriorEvidence()
        {
            using var repo = new TempRepo();
            var file = repo.Write("profile.json","{}");
            var cases = new JsonArray();
            var extra = new JsonArray();
            foreach (var id in new[]{"normal","misread","timeout","no-read","reconnect","retry-timeout","retry-no-read","repeat-print"})
                (cases.Count < 5 ? cases : extra).Add(new JsonObject { ["id"]=id,["fault"]=id,["expected"]="ok",["remaining"]=0,["path"]=new JsonArray("print","ok") });
            var json = new JsonObject { ["cases"]=cases };
            var prior = new LabelCoverage("private-profile",json);
            prior.Restore(file,Path.GetDirectoryName(file));
            prior.Record("normal",new JsonObject { ["id"]="normal",["runId"]="old",["passed"]=true,["actual"]="ok",
                ["remaining"]=0,["path"]=new JsonArray("print","ok") });
            json["extendedCases"]=extra;
            var plan = new LabelCoverage("private-profile",json);
            plan.Restore(file,Path.GetDirectoryName(file));
            var llm = new ScriptedLlm().ThenAnswer("{\"ids\":[\"retry-timeout\",\"retry-timeout\"],\"review\":\"retry\"}");
            Assert.Equal("retry-timeout",Assert.Single((await plan.SuggestAsync(llm,"retry",default)).Ids));
            Assert.DoesNotContain("private-profile",System.Text.Json.JsonSerializer.Serialize(llm.Requests.Single().Messages));
            Assert.Equal("old",Assert.Single(plan.History).RunId);
            Assert.Equal(7,plan.Pending(false).Length);
            foreach (var bad in new[]{"{\"ids\":[\"unknown\"],\"review\":\"x\"}","{\"ids\":[],\"review\":\"x\",\"expected\":\"fail\"}"})
                await Assert.ThrowsAsync<InvalidDataException>(() => plan.SuggestAsync(new ScriptedLlm().ThenAnswer(bad),"retry",default));
        }

        [Fact]
        public void LabelCoverageSeparatesUntestedAndFailedAndRetainsPriorEvidence()
        {
            var cases = new JsonArray();
            foreach (var id in new[]{"normal","misread","timeout","no-read","reconnect"})
                cases.Add(new JsonObject { ["id"]=id,["fault"]=id,["expected"]="ok",["remaining"]=0,["path"]=new JsonArray("print","ok") });
            var plan = new LabelCoverage("profile",new JsonObject { ["cases"]=cases });
            JsonObject Result(string id,string run,string start) => new JsonObject { ["id"]=id,["runId"]=run,
                ["actual"]="ok",["passed"]=true,["remaining"]=0,["path"]=new JsonArray(start,"ok") };
            plan.Record("normal",Result("normal","1","print"));
            Assert.False(plan.Record("timeout",Result("timeout","2","skip")).Passed);
            Assert.Equal("timeout",Assert.Single(plan.Pending(true)));
            Assert.Equal(4,plan.Pending(false).Length);
            plan.Record("timeout",Result("timeout","3","print"));
            Assert.Empty(plan.Pending(true));
            Assert.Equal(3,plan.Pending(false).Length);
            Assert.Equal(3,plan.History.Count);
            Assert.Equal("1",plan.Latest("normal")!.RunId);
            Assert.Throws<InvalidDataException>(() => plan.Record("timeout",Result("timeout","3","print")));
        }
        [Fact]
        public void ChangeBreakpointsRoundTripAndClear()
        {
            var debug = new ScenarioDebugger();
            debug.ReplaceBreakpoints(new[]{2},null,new[]{"tag.Ready","var.Command"});
            Assert.Equal("breakpoints",debug.Take());
            Assert.Equal("change:tag.Ready",(string?)debug.Points()[1]);
            debug.Reconcile(new JsonArray(2),null,new JsonArray("var.Command"));
            Assert.Equal("var.Command",Assert.Single(debug.DataPoints));
            debug.Observe(JsonNode.Parse("{'dataHits':[{'target':'var.Command','before':1,'after':2,'origin':'debugger'}]}".Replace('\'','"'))!.AsObject());
            Assert.Contains("DATA BREAKPOINT",debug.WatchText);
            Assert.Contains("1 → 2",debug.WatchText);
            Assert.Throws<ArgumentException>(() => debug.ReplaceBreakpoints(new[]{1},null,new[]{"var.secret"}));
            Assert.Contains(2,debug.Breakpoints);
            debug.ReplaceBreakpoints(Array.Empty<int>(),null,Array.Empty<string>());
            Assert.Empty(debug.Points());
        }
        [Fact]
        public void ObservedTagChangesAreNotAttributedToTheObservingStep()
        {
            var debug = new ScenarioDebugger();
            debug.Observe(JsonNode.Parse("{'changes':[{'index':1,'origin':'observed','target':'tag.Run','before':0,'after':1},{'index':2,'origin':'confirmed-write','target':'tag.Stop','after':1}]}".Replace('\'','"'))!.AsObject());
            Assert.Contains("Step 2 • observed • writer unknown • tag.Run",debug.WatchText);
            Assert.Contains("Step 3 • confirmed-write • tag.Stop",debug.WatchText);
        }
        [Fact]
        public void RegressionStartsWithFailedCaseAndOnlyIncludesSameMode()
        {
            var json = "{'scenarios':[{'id':'normal'},{'id':'manual','modes':['other']},{'id':'bad','modes':['test']},{'id':'timeout'}]}".Replace('\'','"');
            Assert.Equal(new[]{"bad","normal","timeout"},ScenarioExecution.RegressionOrder(json,"test","bad"));
            Assert.Throws<InvalidDataException>(() => ScenarioExecution.RegressionOrder(json,"other","bad"));
        }
        [Fact]
        public async Task TraceRecordsEachPauseOnceAndYieldsPendingStep()
        {
            var llm = new ScriptedLlm().ThenAnswer("{\"start\":1,\"reason\":\"check PLC\"}");
            var trace = await ScenarioTrace.PlanAsync(llm,2,"failure","items",default);
            var debug = new ScenarioDebugger();
            var progress = new ScenarioProgress("run","paused",1,new Dictionary<int,string>(),"");
            debug.Update(7);
            debug.Observe(JsonNode.Parse("{\"watch\":{\"tag.Ready\":1,\"text\":\"secret\"}}")!.AsObject());
            Assert.Null(trace.Observe(debug,progress));
            Assert.Equal("step",debug.Take());
            Assert.Null(trace.Observe(debug,progress));
            Assert.Null(debug.Take());
            debug.Update(8);
            Assert.Null(trace.Observe(debug,progress with { Current = 2 }));
            Assert.Equal(2,trace.Count);
            Assert.Contains("tag.Ready",trace.Evidence("{}"));
            Assert.DoesNotContain("secret",trace.Evidence("{}"));
            trace.Release(debug);
            Assert.Null(debug.Take());
            debug.Update(9);
            trace.Observe(debug,progress with { Current = 3 });
            Assert.Null(debug.Take());
        }

        [Fact]
        public void TraceStopsAtLimitAndRejectsUnexpectedPositions()
        {
            var debug = new ScenarioDebugger();
            var trace = new ScenarioTrace(0,31,"watch");
            var progress = new ScenarioProgress("run","paused",0,new Dictionary<int,string>(),"");
            for (int i = 0; i < 32; i++)
            {
                debug.Update(i+1);
                Assert.Null(trace.Observe(debug,progress with { Current = i }));
                Assert.Equal("step",debug.Take());
            }
            debug.Update(33);
            Assert.NotNull(trace.Observe(debug,progress with { Current = 32 }));
            Assert.Null(debug.Take());
            Assert.Throws<InvalidDataException>(() => new ScenarioTrace(0,32,"watch"));
            Assert.NotNull(new ScenarioTrace(1,1,"watch").Observe(debug,progress));
            Assert.Null(debug.Take());
        }
        [Fact]
        public void Trusted_installation_is_on_demand_and_read_only_by_default()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc);
            var config = new NexaConfig();
            BuiltInMcpRegistry.AddTo(config, repo.Root, Path.GetDirectoryName(exe), Array.Empty<string>());
            var server = config.McpServers["testbench"];
            Assert.Equal(exe, server.Command);
            Assert.Equal(new[] { "mcp", "--root", repo.Root }, server.Args);
            Assert.Equal("onRequest", server.Offer);
            Assert.Contains("tb_plan", server.Tools);
            Assert.Contains("tb_workflow_export", server.Tools);
            Assert.Contains("tb_validate_draft", server.Tools);
            Assert.Contains("tb_import_native", server.Tools);
            Assert.Contains("tb_diagnose", server.Tools);
            Assert.Contains("tb_retest_plan", server.Tools);
            Assert.DoesNotContain("tb_run_retest", server.Tools);
            Assert.DoesNotContain("tb_run_start", server.Tools);
            Assert.DoesNotContain("tb_create_draft", server.Tools);
            Assert.True(server.BuiltIn!.IsWantedFor("NexaOps.Work scenario", false));
            Assert.False(server.BuiltIn.IsWantedFor("PLC register", false));
        }

        [Fact]
        public void Owner_can_opt_in_to_local_run_and_draft_without_auto_start()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc);
            var config = new NexaConfig { TestBench = new TestBenchOptions { Executable = exe, AllowLocalRun = true, AllowDraftWrite = true } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, Path.GetDirectoryName(exe), Array.Empty<string>());
            var server = config.McpServers["testbench"];
            Assert.Equal(new[] { "mcp", "--root", repo.Root, "--allow-local-run" }, server.Args);
            Assert.Contains("tb_run_start", server.Tools);
            Assert.Contains("tb_run_cancel", server.Tools);
            Assert.Contains("tb_run_retest", server.Tools);
            Assert.Contains("tb_create_draft", server.Tools);
            Assert.Equal("onRequest", server.Offer);
        }

        [Theory]
        [InlineData(true, true, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public async Task Graph_checks_require_current_revision_and_read_only_server(bool readOnly, bool matches, bool executed)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, false, false);
            const string draft = "{\"id\":\"한글\"}";
            int checks = 0;
            var transport = new FakeMcpTransport((method, parameters) =>
            {
                if (method == "tools/list") return new JsonObject
                {
                    ["tools"] = new JsonArray(FakeMcpTransport.Tool("authoring_catalog", readOnly: true),
                        FakeMcpTransport.Tool("tb_authoring_guide", readOnly: true),
                        FakeMcpTransport.Tool("tb_validate_draft", readOnly: true),
                        FakeMcpTransport.Tool("tb_validate_all", readOnly: readOnly))
                };
                if (method != "tools/call") return FakeMcpTransport.DefaultHandler(method, parameters);
                string text;
                if (McpClient.Str(parameters!["name"]) == "authoring_catalog")
                    text = System.Text.Json.JsonSerializer.Serialize(new { version = 1, skills = new[] {
                        new { skillId = "testbench-scenario", artifactKind = "scenario", format = "nexa-scenario/0.1",
                            guideTool = "tb_authoring_guide", checkTool = "tb_validate_draft", version = "1.0" } } });
                else
                {
                    Assert.Equal("tb_validate_all",McpClient.Str(parameters["name"]));
                    Assert.Equal(draft,McpClient.Str(parameters["arguments"]!["json"]));
                    checks++;
                    text = System.Text.Json.JsonSerializer.Serialize(new { valid = true, workflowValid = true, plans = 2,
                        visibleSteps = 5, saved = false, executed, profileRevision = NexaCoder.Core.Files.BackupStore.HashBytes(
                            System.Text.Encoding.UTF8.GetBytes(matches ? draft : "old")) });
                }
                return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
            });
            using var manager = new McpManager(config, repo.Root, _ => transport);
            var server = manager.Servers.Single(s => s.Name == BuiltInMcpRegistry.TestBench);
            var check = ScenarioValidation.CheckAsync(server,draft,CancellationToken.None);
            if (!readOnly) await Assert.ThrowsAsync<InvalidOperationException>(() => check);
            else if (!matches || executed) await Assert.ThrowsAsync<InvalidDataException>(() => check);
            else Assert.Equal(new ScenarioValidation(2,5),await check);
            Assert.Equal(readOnly ? 1 : 0,checks);
        }

        [Theory]
        [InlineData("1.0", "TestBench scenario v1.0")]
        [InlineData("invalid", "Scenario guide unavailable")]
        public async Task Trusted_catalog_matches_only_installed_tools_and_disconnect_clears_status(string version, string expected)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, false, false);
            var transport = new FakeMcpTransport((method, parameters) =>
            {
                if (method == "tools/list") return new JsonObject
                {
                    ["tools"] = new JsonArray(FakeMcpTransport.Tool("authoring_catalog", readOnly: true),
                        FakeMcpTransport.Tool("tb_authoring_guide", readOnly: true),
                        FakeMcpTransport.Tool("tb_validate_draft", readOnly: true))
                };
                if (method != "tools/call") return FakeMcpTransport.DefaultHandler(method, parameters);
                Assert.Equal("authoring_catalog", McpClient.Str(parameters!["name"]));
                var catalog = System.Text.Json.JsonSerializer.Serialize(new { version = 1, skills = new[] {
                    new { skillId = "testbench-scenario", version, artifactKind = "scenario", format = "nexa-scenario/0.1",
                        guideTool = "tb_authoring_guide", checkTool = "tb_validate_draft" }
                } });
                return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = catalog }) };
            });
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("NexaTestBench 시나리오", _ => { }, CancellationToken.None);
            var server = manager.Servers.Single(s => s.Name == BuiltInMcpRegistry.TestBench);
            Assert.StartsWith(expected, server.AuthoringStatus);
            Assert.Equal(1, Calls(transport));
            await server.StopAsync();
            Assert.Empty(server.AuthoringStatus);
        }


        [Fact]
        public async Task OwnerRuntimeObservationInitializationRequiresFreshApprovalAndExactRevision()
        {
            using var pc=new TempRepo();using var repo=new TempRepo();
            var config=TestBenchConfig(Install(pc),repo.Root,true);var transport=RetestServer();
            using var manager=new McpManager(config,repo.Root,_=>transport);await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
            var tool=manager.Tools.Cast<McpTool>().Single(x=>x.ToolName=="tb_run_start");
            var valid=new {profile="observer.json",mode="client",scenario="REPEAT",confirm=true,profileRevision=new string('a',64),observeSecsMetadata=true};
            var allowed=new[]{new PermissionRule(PermissionEngine.McpAction,"testbench/*",PermissionEffect.Allow)};
            Assert.True((await tool.Run(repo.Context(autoApprove:true,rules:allowed),valid)).IsError); // standing allowance not fresh consent
            Assert.Equal(0,Calls(transport));
            var approve=new FixedApproval(ApprovalAnswer.Yes);
            Assert.True((await tool.Run(repo.Context(autoApprove:false,prompt:approve),new{profile="observer.json",mode="client",scenario="REPEAT",confirm=true,profileRevision="latest",observeSecsMetadata=true})).IsError);
            Assert.True((await tool.Run(repo.Context(autoApprove:false,prompt:approve),new{profile="observer.json",mode="client",scenario="REPEAT",confirm=false,profileRevision=new string('a',64),observeSecsMetadata=true})).IsError);
            Assert.Empty(approve.Requests);Assert.Equal(0,Calls(transport));
            var deny=new FixedApproval(ApprovalAnswer.No);Assert.True((await tool.Run(repo.Context(autoApprove:false,prompt:deny),valid)).IsError);
            Assert.True(Assert.Single(deny.Requests).EveryTime);Assert.Equal(0,Calls(transport));
            Assert.False((await tool.Run(repo.Context(autoApprove:false,prompt:approve),valid)).IsError);
            Assert.True(Assert.Single(approve.Requests).EveryTime);Assert.Equal(1,Calls(transport));
            Assert.False((await tool.Run(repo.Context(autoApprove:false,prompt:new FixedApproval(ApprovalAnswer.Yes)),new{profile="observer.json",mode="client",scenario="REPEAT",confirm=true})).IsError);
            Assert.Equal(2,Calls(transport)); // legacy valid start retains old permission path, not observation.
        }

        [Theory]
        [InlineData(true,true)]
        [InlineData(false,true)]
        [InlineData(true,false)]
        public async Task OwnerRuntimeObservationOnlyOnOptInReadOnlyConnection(bool allowLocalRun,bool readOnly)
        {
            using var pc=new TempRepo();using var repo=new TempRepo();
            var config=TestBenchConfig(Install(pc),repo.Root,allowLocalRun,false);
            var fields=new[]{"runId","observationRunId","profileId","profileRevision","effectiveBindingRevision","mode","scenario","afterCursor"};
            var props=new JsonObject();foreach(var field in fields)props[field]=new JsonObject{["type"]=field=="afterCursor"?"integer":"string"};
            var schema=new JsonObject{["type"]="object",["properties"]=props,["required"]=new JsonArray(fields.Select(x=>(JsonNode?)JsonValue.Create(x)).ToArray()),["additionalProperties"]=false};
            var tool=FakeMcpTransport.Tool("tb_debug_inspect",readOnly:readOnly);tool["inputSchema"]=schema.DeepClone();
            var receipt=new JsonObject{["type"]="object",["properties"]=new JsonObject{["schema"]=new JsonObject{["type"]="string"},
                ["scope"]=new JsonObject{["type"]="object"},["cursor"]=new JsonObject{["type"]="integer"},["gap"]=new JsonObject{["type"]="boolean"},
                ["completed"]=new JsonObject{["type"]="boolean"},["events"]=new JsonObject{["type"]="array",["items"]=new JsonObject{["type"]="object"}}},
                ["required"]=new JsonArray("schema","scope","cursor","gap","completed","events")};
            var description=new JsonObject{["schema"]="nexa-authoring/2",["items"]=new JsonArray(new JsonObject{
                ["skillId"]="testbench-runtime-observation",["version"]="1.0",["artifactKind"]="runtime-observation",["formats"]=new JsonArray("nexa-secs-observation/1"),
                ["capabilities"]=new JsonArray(new JsonObject{["key"]="readSecsObservation",["tool"]="tb_debug_inspect",["operation"]="read",
                    ["requestSchema"]=schema.DeepClone(),["receiptSchema"]=receipt,["requiresExactRevision"]=false,["requiresFreshConfirmation"]=false})})}.ToJsonString();
            JsonObject? sent=null;bool malformed=false;
            var transport=new FakeMcpTransport((method,args)=>{
                if(method=="tools/list")return new JsonObject{["tools"]=new JsonArray(FakeMcpTransport.Tool("authoring_catalog",readOnly:true),tool.DeepClone())};
                if(method=="tools/call"){
                    bool catalog=McpClient.Str(args!["name"])=="authoring_catalog";
                    if(!catalog)sent=(JsonObject)args["arguments"]!.DeepClone();
                    return new JsonObject{["content"]=new JsonArray(new JsonObject{["type"]="text",["text"]=catalog?description:
                        malformed?"{}":"{\"schema\":\"nexa-secs-observation/1\",\"scope\":{},\"cursor\":1,\"gap\":false,\"completed\":false,\"events\":[]}"})};
                }
                return FakeMcpTransport.DefaultHandler(method,args);
            });
            using var manager=new McpManager(config,repo.Root,_=>transport);
            await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
            var server=manager.Find("testbench")!;bool expected=allowLocalRun&&readOnly;
            Assert.Equal(expected,server.Tools.Any(t=>t.Name=="tb_debug_inspect"));
            var matches=manager.FindAuthoringSkills("runtime-observation","nexa-secs-observation/1");
            Assert.Equal(expected?1:0,matches.Count);
            Assert.Equal(expected,new ToolRegistry().AddProvider(manager).ForMode(AgentMode.Plan).Any(t=>t.Name=="testbench_tb_debug_inspect"));
            Assert.Null(sent);
            if(!expected)return;
            var cap=Assert.Single(Assert.Single(matches).Skill.Capabilities);
            var request=new JsonObject{["runId"]=Guid.NewGuid().ToString("N"),["observationRunId"]=Guid.NewGuid().ToString(),["profileId"]="synthetic",
                ["profileRevision"]=new string('a',64),["effectiveBindingRevision"]="",["mode"]="client",["scenario"]="REPEAT",["afterCursor"]=0};
            var approved=repo.Context(autoApprove:false,prompt:new FixedApproval(ApprovalAnswer.Yes));
            Assert.True((await server.InvokeAuthoringAsync(cap,request,repo.Context(autoApprove:false,prompt:new FixedApproval(ApprovalAnswer.No)),CancellationToken.None)).IsError);Assert.Null(sent);
            var invalid=(JsonObject)request.DeepClone();invalid["afterCursor"]="0";
            Assert.True((await server.InvokeAuthoringAsync(cap,invalid,approved,CancellationToken.None)).IsError);Assert.Null(sent);
            Assert.False((await server.InvokeAuthoringAsync(cap,request,approved,CancellationToken.None)).IsError);Assert.True(JsonNode.DeepEquals(request,sent));
            malformed=true;Assert.True((await server.InvokeAuthoringAsync(cap,request,approved,CancellationToken.None)).IsError);
            await server.StopAsync();int count=Calls(transport);Assert.Empty(manager.FindAuthoringSkills("runtime-observation","nexa-secs-observation/1"));
            Assert.True((await server.InvokeAuthoringAsync(cap,request,approved,CancellationToken.None)).IsError);Assert.Equal(count,Calls(transport));
        }

        [Theory]
        [InlineData(false,true)]
        [InlineData(true,true)]
        [InlineData(false,false)]
        public async Task OwnerReadOnlyReviewAndCoverageAreDiscoveredButExecutionDeferred(bool allowRun,bool readOnly)
        {
            using var pc=new TempRepo();using var repo=new TempRepo();
            var config=TestBenchConfig(Install(pc),repo.Root,allowRun,false);
            var spec=FakeMcpTransport.Tool("tb_spec_review",readOnly:readOnly);
            var coverage=FakeMcpTransport.Tool("tb_coverage_plan",readOnly:readOnly);
            string catalog=new JsonObject{["schema"]="nexa-authoring/2",["items"]=new JsonArray(new JsonObject{
                ["skillId"]="spec-review",["version"]="1.0",["artifactKind"]="specification",["formats"]=new JsonArray("nexa-signals/1"),
                ["capabilities"]=new JsonArray(new JsonObject{["key"]="reviewSpecification",["tool"]="tb_spec_review",["operation"]="preview",
                    ["requestSchema"]=spec["inputSchema"]!.DeepClone(),["receiptSchema"]=new JsonObject{["type"]="object"},
                    ["requiresExactRevision"]=false,["requiresFreshConfirmation"]=false})})}.ToJsonString();
            var transport=new FakeMcpTransport((method,args)=>{
                if(method=="tools/list")return new JsonObject{["tools"]=new JsonArray(FakeMcpTransport.Tool("authoring_catalog",readOnly:true),
                    spec.DeepClone(),coverage.DeepClone(),FakeMcpTransport.Tool("tb_coverage_run",readOnly:true),FakeMcpTransport.Tool("tb_coverage_retest",readOnly:true),
                    FakeMcpTransport.Tool("tb_spec_create",readOnly:true))};
                if(method=="tools/call")return new JsonObject{["content"]=new JsonArray(new JsonObject{["type"]="text",["text"]=catalog})};
                return FakeMcpTransport.DefaultHandler(method,args);
            });
            using var manager=new McpManager(config,repo.Root,_=>transport);
            await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
            var server=manager.Find("testbench")!;
            Assert.Equal(readOnly,server.Tools.Any(x=>x.Name=="tb_spec_review"));
            Assert.Equal(readOnly,server.Tools.Any(x=>x.Name=="tb_coverage_plan"));
            Assert.Equal(readOnly,manager.FindAuthoringSkills("specification","nexa-signals/1").Count==1);
            var plan=new ToolRegistry().AddProvider(manager).ForMode(AgentMode.Plan);
            Assert.Equal(readOnly,plan.Any(x=>x.Name=="testbench_tb_spec_review"));
            Assert.Equal(readOnly,plan.Any(x=>x.Name=="testbench_tb_coverage_plan"));
            Assert.DoesNotContain(server.Tools,x=>x.Name is "tb_coverage_run" or "tb_coverage_retest" or "tb_spec_create");
            Assert.DoesNotContain(plan,x=>x.Name is "testbench_tb_coverage_run" or "testbench_tb_coverage_retest" or "testbench_tb_spec_create");
            Assert.Equal(1,Calls(transport)); // Catalog only; no runtime requests.
        }

        // Explicit opt-in to a separately built, owner-approved executable; ordinary test runs report a skip.
        public sealed class LocalOwnerCatalogFactAttribute:FactAttribute
        {
            public LocalOwnerCatalogFactAttribute()
            {
                if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXA_TESTBENCH_VERIFIED_EXE")))
                    Skip="Set NEXA_TESTBENCH_VERIFIED_EXE to the verified owner console for isolated read-only stdio integration.";
            }
        }

        [LocalOwnerCatalogFact]
        public async Task OwnerRuntimeObservationActualStdioCatalogDoesNotStartRun()
        {
            string exe=Environment.GetEnvironmentVariable("NEXA_TESTBENCH_VERIFIED_EXE")!;Assert.True(File.Exists(exe));
            using var repo=new TempRepo();
            foreach(bool allow in new[]{false,true})
            {
                var config=TestBenchConfig(exe,repo.Root,allow,false);
                using var manager=new McpManager(config,repo.Root);await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
                var server=manager.Find("testbench")!;Assert.True(server.IsConnected,server.Problem);
                var matches=manager.FindAuthoringSkills("runtime-observation","nexa-secs-observation/1");Assert.Equal(allow?1:0,matches.Count);
                Assert.Equal(allow,server.Tools.Any(t=>t.Name=="tb_debug_inspect"&&t.ReadOnlyHint));
                if(allow)
                {
                    var cap=Assert.Single(Assert.Single(matches).Skill.Capabilities);
                    var query=new JsonObject{["runId"]=Guid.NewGuid().ToString("N"),["observationRunId"]=Guid.NewGuid().ToString(),["profileId"]="synthetic",
                        ["profileRevision"]=new string('a',64),["effectiveBindingRevision"]="",["mode"]="client",["scenario"]="REPEAT",["afterCursor"]=0};
                    var receipt=await server.InvokeAuthoringAsync(cap,query,repo.Context(autoApprove:false,prompt:new FixedApproval(ApprovalAnswer.Yes)),CancellationToken.None);
                    Assert.True(receipt.IsError); // Owner has no admitted matching run; catalog discovery cannot create one.
                }
                await server.StopAsync();Assert.Empty(manager.FindAuthoringSkills("runtime-observation","nexa-secs-observation/1"));
            }
            Assert.False(Directory.Exists(Path.Combine(repo.Root,"mcp-results")));
        }

        [LocalOwnerCatalogFact]
        public async Task OwnerCatalogActualStdioReviewUsesTypedReceiptAndNeverExecutes()
        {
            string exe=Environment.GetEnvironmentVariable("NEXA_TESTBENCH_VERIFIED_EXE")!;
            Assert.True(File.Exists(exe));using var repo=new TempRepo();
            const string map="<PLCDriver><BlockMap><Block Name=\"REQ\" DeviceCode=\"M\" HeadDevice=\"100\" Points=\"1\"><Item Name=\"START\" Offset=\"0\" Points=\"1\" Representation=\"BIT\"/></Block><Block Name=\"STATUS\" DeviceCode=\"M\" HeadDevice=\"200\" Points=\"1\"><Item Name=\"READY\" Offset=\"0\" Points=\"1\" Representation=\"BIT\"/></Block></BlockMap></PLCDriver>";
            repo.Write("spec-map.xml",map);
            var config=TestBenchConfig(exe,repo.Root,false,false);
            using var manager=new McpManager(config,repo.Root);
            await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
            var server=manager.Find("testbench")!;Assert.True(server.IsConnected,server.Problem);
            Assert.Contains(server.Tools,x=>x.Name=="tb_coverage_plan"&&x.ReadOnlyHint);
            Assert.DoesNotContain(server.Tools,x=>x.Name is "tb_coverage_run" or "tb_coverage_retest" or "tb_spec_create" or "tb_run_start");
            var match=Assert.Single(manager.FindAuthoringSkills("specification","nexa-signals/1"));
            var review=Assert.Single(match.Skill.Capabilities.Where(x=>x.Tool=="tb_spec_review"));
            JsonObject Row(string signal,string address,string relation,string source,string location)=>new(){
                ["device"]="PLC1",["signal"]=signal,["address"]=address,["width"]="1",["type"]="bit",["unit"]="bool",
                ["protocol"]="MC3E",["role"]="listen",["port"]="5001",["relation"]=relation,["value"]="1",
                ["source"]=source,["location"]=location,["raw"]=signal+" "+address};
            var rows=new JsonArray(Row("REQ.START","m0100","trigger","signals.xlsx","Sheet1!A2:K2"),
                Row("STATUS.READY","M200","reply","signals.xlsx","Sheet1!A3:K3"),Row("REQ.START","M101","trigger","manual.pdf","p.3 row 1"));
            var doc=new JsonObject{["schema"]="nexa-signals/1",["rows"]=rows};
            var args=new JsonObject{["json"]=doc.ToJsonString(),["map"]="spec-map.xml"};
            var context=repo.Context(autoApprove:false,prompt:new FixedApproval(ApprovalAnswer.Yes));
            var first=await server.InvokeAuthoringAsync(review,args,context,CancellationToken.None);
            Assert.False(first.IsError,first.Output);var result=JsonNode.Parse(first.Output)!;
            Assert.Equal("nexa-signal-review/1",(string?)result["schema"]);Assert.False((bool)result["workflowValid"]!);
            args["selectedRows"]=new JsonArray(0,1);args["expectedRevision"]=result["revision"]!.DeepClone();
            var selected=await server.InvokeAuthoringAsync(review,args,context,CancellationToken.None);
            Assert.False(selected.IsError,selected.Output);result=JsonNode.Parse(selected.Output)!;
            Assert.True((bool)result["workflowValid"]!);Assert.False((bool)result["saved"]!);Assert.False((bool)result["executed"]!);
            Assert.Equal(map,repo.Read("spec-map.xml"));Assert.Single(Directory.GetFiles(repo.Root));
            await server.StopAsync();Assert.Empty(manager.FindAuthoringSkills("specification","nexa-signals/1"));
        }

        [LocalOwnerCatalogFact]
        public async Task GenericDocumentReadAndAuthoringPreviewInvokeActualOwnerWithFreshEvidenceOnly()
        {
            string exe=Environment.GetEnvironmentVariable("NEXA_TESTBENCH_VERIFIED_EXE")!;using var repo=new TempRepo();
            const string map="<PLCDriver><BlockMap><Block Name=\"REQ\" DeviceCode=\"M\" HeadDevice=\"100\" Points=\"1\"><Item Name=\"START\" Offset=\"0\" Points=\"1\" Representation=\"BIT\"/></Block><Block Name=\"STATUS\" DeviceCode=\"M\" HeadDevice=\"200\" Points=\"1\"><Item Name=\"READY\" Offset=\"0\" Points=\"1\" Representation=\"BIT\"/></Block></BlockMap></PLCDriver>";
            repo.Write("map.xml",map);string source=repo.Write("spec.tsv","PLC1\tREQ.START\tM100\t1\tBIT\tbool\tmc3e\tlisten\t5001\ttrigger\t1\nPLC1\tSTATUS.READY\tM200\t1\tBIT\tbool\tmc3e\tlisten\t5001\treply\t1");
            var config=TestBenchConfig(exe,repo.Root,false,false);using var manager=new McpManager(config,repo.Root);await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
            var context=repo.Context(autoApprove:false,prompt:new FixedApproval(ApprovalAnswer.Yes));
            var raw=await new NexaCoder.Tools.ReadTool().Run(context,new{path="spec.tsv",view="document-evidence"});Assert.False(raw.IsError,raw.Output);
            string digest=(string)JsonNode.Parse(raw.Output)!["sourceSha256"]!;
            var discover=await new NexaCoder.Tools.AuthoringDiscoverTool(manager).Run(context,new{artifactKind="document-evidence",format="nexa-document-evidence/1"});
            Assert.False(discover.IsError,discover.Output);Assert.Contains("reviewDocument",discover.Output);
            Assert.DoesNotContain(manager.Tools.OfType<McpTool>(),x=>x.ToolName=="tb_document_review");
            JsonObject Row(string signal,string address,string relation,string id)
            {
                var values=new JsonObject{["device"]="PLC1",["signal"]=signal,["address"]=address,["width"]="1",["type"]="BIT",["unit"]="bool",["protocol"]="mc3e",["role"]="listen",["port"]="5001",["relation"]=relation,["value"]="1"};
                var citations=new JsonObject();foreach(var field in values)citations[field.Key]=new JsonArray(new JsonObject{["sourceSha256"]=digest,["fragmentId"]=id});
                return new JsonObject{["values"]=values,["citations"]=citations};
            }
            var proposal=new JsonObject{["schema"]="nexa-grounded-signals/1",["rows"]=new JsonArray(Row("REQ.START","M100","trigger","f-000001"),Row("STATUS.READY","M200","reply","f-000002"))};
            var arguments=new JsonObject{["json"]=proposal.ToJsonString(),["map"]="map.xml"};
            var request=new JsonObject{["server"]="testbench",["skillId"]="grounded-specification",["capability"]="reviewDocument",["artifactKind"]="document-evidence",["format"]="nexa-document-evidence/1",
                ["sources"]=new JsonArray(new JsonObject{["path"]="spec.tsv",["sourceRevision"]=digest}),["arguments"]=arguments};
            var tool=new NexaCoder.Tools.AuthoringPreviewTool(manager);var result=await tool.Run(context,request);
            Assert.False(result.IsError,result.Output);var receipt=JsonNode.Parse(result.Output)!;Assert.True((bool)receipt["workflowValid"]!);Assert.False((bool)receipt["saved"]!);Assert.False((bool)receipt["executed"]!);
            arguments["evidence"]="[]";Assert.True((await tool.Run(context,request)).IsError);arguments.Remove("evidence");
            var denied=repo.Context(autoApprove:true,rules:new[]{new PermissionRule("read","spec.tsv",PermissionEffect.Deny)});Assert.True((await tool.Run(denied,request)).IsError);
            File.AppendAllText(source,"\nchanged");Assert.True((await tool.Run(context,request)).IsError);
            Assert.Equal(map,repo.Read("map.xml"));Assert.Equal(2,Directory.GetFiles(repo.Root).Length);
        }
        [Fact]
        public async Task AuthoringV2BoundBrokerRequiresCurrentConnectionPermissionAndValidReceipt()
        {
            using var pc=new TempRepo();using var repo=new TempRepo();using var other=new TempRepo();
            var config=TestBenchConfig(Install(pc),repo.Root,false,false);
            bool invalidReceipt=false;
            var tool=FakeMcpTransport.Tool("tb_validate_draft",readOnly:true);
            string catalog=new JsonObject{["schema"]="nexa-authoring/2",["items"]=new JsonArray(new JsonObject{
                ["skillId"]="generic",["version"]="1.0",["artifactKind"]="scenario",["formats"]=new JsonArray("nexa-scenario/0.1"),
                ["capabilities"]=new JsonArray(new JsonObject{["key"]="checkDraft",["tool"]="tb_validate_draft",["operation"]="check",
                    ["requestSchema"]=tool["inputSchema"]!.DeepClone(),["receiptSchema"]=new JsonObject{["type"]="object"},
                    ["requiresExactRevision"]=false,["requiresFreshConfirmation"]=true})})}.ToJsonString();
            var transport=new FakeMcpTransport((method,parameters)=>{
                if(method=="tools/list")return new JsonObject{["tools"]=new JsonArray(FakeMcpTransport.Tool("authoring_catalog",readOnly:true),tool.DeepClone())};
                if(method!="tools/call")return FakeMcpTransport.DefaultHandler(method,parameters);
                string response=McpClient.Str(parameters!["name"])=="authoring_catalog"?catalog:(invalidReceipt?"[]":"{\"valid\":true}");
                return new JsonObject{["content"]=new JsonArray(new JsonObject{["type"]="text",["text"]=response})};
            });
            using var manager=new McpManager(config,repo.Root,_=>transport);
            await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
            var match=Assert.Single(manager.FindAuthoringSkills("scenario","nexa-scenario/0.1"));
            Assert.Empty(manager.FindAuthoringSkills("scenario","native/1"));
            Assert.Empty(manager.FindAuthoringSkills("scenario","nexa-scenario/0.1","other"));
            var cap=Assert.Single(match.Skill.Capabilities);
            var args=new JsonObject{["text"]="fixture"};
            int baseline=Calls(transport);
            var allowed=new[]{new PermissionRule(PermissionEngine.McpAction,"testbench/*",PermissionEffect.Allow)};
            Assert.True((await match.Server.InvokeAuthoringAsync(cap,args,repo.Context(autoApprove:true,rules:allowed),CancellationToken.None)).IsError);
            Assert.True((await match.Server.InvokeAuthoringAsync(cap,args,other.Context(autoApprove:true),CancellationToken.None)).IsError);
            Assert.Equal(baseline,Calls(transport));
            var deny=new FixedApproval(ApprovalAnswer.No);
            Assert.True((await match.Server.InvokeAuthoringAsync(cap,args,repo.Context(prompt:deny),CancellationToken.None)).IsError);
            Assert.Equal(baseline,Calls(transport));
            var approve=new FixedApproval(ApprovalAnswer.Yes);
            Assert.False((await match.Server.InvokeAuthoringAsync(cap,args,repo.Context(prompt:approve),CancellationToken.None)).IsError);
            Assert.Equal(baseline+1,Calls(transport));
            invalidReceipt=true;
            Assert.True((await match.Server.InvokeAuthoringAsync(cap,args,repo.Context(prompt:approve),CancellationToken.None)).IsError);
            Assert.Equal(baseline+2,Calls(transport));
            await match.Server.StopAsync();Assert.Empty(manager.FindAuthoringSkills("scenario","nexa-scenario/0.1"));
            Assert.True((await match.Server.InvokeAuthoringAsync(cap,args,repo.Context(prompt:approve),CancellationToken.None)).IsError);
            Assert.Equal(baseline+2,Calls(transport));
        }



        [Fact]
        public async Task AuthoringV2DisambiguatesSameSkillByServerAndDoesNotInspectDeniedCatalog()
        {
            using var pc=new TempRepo();using var repo=new TempRepo();
            var config=TestBenchConfig(Install(pc),repo.Root,false,false);
            // Synthetic owner-installed server identities. Repository JSON cannot set BuiltIn.
            config.McpServers["other"]=config.McpServers["testbench"];
            config.McpServers["blocked"]=config.McpServers["testbench"];
            config.Permissions.Add(new PermissionRule(PermissionEngine.McpAction,"blocked/authoring_catalog",PermissionEffect.Deny));
            FakeMcpTransport Fixture()
            {
                var tool=FakeMcpTransport.Tool("tb_validate_draft",readOnly:true);
                string catalog=new JsonObject{["schema"]="nexa-authoring/2",["items"]=new JsonArray(new JsonObject{
                    ["skillId"]="same-skill",["version"]="1.0",["artifactKind"]="scenario",["formats"]=new JsonArray("nexa-scenario/0.1"),
                    ["capabilities"]=new JsonArray(new JsonObject{["key"]="checkDraft",["tool"]="tb_validate_draft",["operation"]="check",
                        ["requestSchema"]=tool["inputSchema"]!.DeepClone(),["receiptSchema"]=new JsonObject{["type"]="object"},
                        ["requiresExactRevision"]=false,["requiresFreshConfirmation"]=false})})}.ToJsonString();
                return new FakeMcpTransport((m,p)=>{
                    if(m=="tools/list")return new JsonObject{["tools"]=new JsonArray(FakeMcpTransport.Tool("authoring_catalog",readOnly:true),tool.DeepClone())};
                    if(m!="tools/call")return FakeMcpTransport.DefaultHandler(m,p);
                    return new JsonObject{["content"]=new JsonArray(new JsonObject{["type"]="text",["text"]=catalog})};
                });
            }
            var transports=new Dictionary<string,FakeMcpTransport>();
            using var manager=new McpManager(config,repo.Root,s=>transports[s.Name]=Fixture());
            await manager.PrepareAsync("TestBench HCM",_=>{},CancellationToken.None);
            var matches=manager.FindAuthoringSkills("scenario","nexa-scenario/0.1");
            Assert.Equal(2,matches.Count);
            Assert.Single(manager.FindAuthoringSkills("scenario","nexa-scenario/0.1","other"));
            Assert.Equal(0,Calls(transports["blocked"]));
            var a=matches[0];var b=matches[1];
            Assert.True((await b.Server.InvokeAuthoringAsync(Assert.Single(a.Skill.Capabilities),new JsonObject(),repo.Context(autoApprove:true),CancellationToken.None)).IsError);
            Assert.Equal(1,Calls(transports[b.Server.Name]));
        }


        static FakeMcpTransport RetestServer() => new((method, parameters) => method == "tools/list"
            ? new JsonObject
            {
                ["tools"] = new JsonArray(
                    FakeMcpTransport.Tool("tb_validate_draft", readOnly: true),
                    FakeMcpTransport.Tool("tb_import_native", readOnly: true),
                    FakeMcpTransport.Tool("tb_diagnose", readOnly: true),
                    FakeMcpTransport.Tool("tb_retest_plan", readOnly: true),
                    // A server may falsely mark the mutation safe for plan mode.
                    FakeMcpTransport.Tool("tb_run_retest", readOnly: true),
                    FakeMcpTransport.Tool("tb_run_start", readOnly: true),
                    FakeMcpTransport.Tool("tb_create_draft", readOnly: true),
                    FakeMcpTransport.Tool("unknown_tool", readOnly: true)),
            }
            : FakeMcpTransport.DefaultHandler(method, parameters));

        static NexaConfig TestBenchConfig(string exe, string root, bool allowLocalRun, bool allowDraftWrite = false)
        {
            var config = new NexaConfig { TestBench = new TestBenchOptions { Executable = exe, AllowLocalRun = allowLocalRun, AllowDraftWrite = allowDraftWrite } };
            BuiltInMcpRegistry.AddTo(config, root, Path.GetDirectoryName(exe), Array.Empty<string>());
            return config;
        }

        static object RetestArguments(bool confirm = true, bool resetConfirmed = true) =>
            new { priorResult = "out/old/result.json", profile = "profiles/demo.json", mode = "hcm", scenario = "H01", confirm, resetConfirmed };

        [Fact]
        public void Debug_writes_are_bound_to_current_watch_and_pause()
        {
            var debug = new ScenarioDebugger();
            debug.Update(3);
            debug.Observe(JsonNode.Parse("{\"watch\":{\"tag.Ready\":0,\"step.index\":1},\"writable\":{\"tag.Ready\":\"bool\"},\"versions\":{\"tag.Ready\":2}}")!.AsObject());
            var target = Assert.Single(debug.Writable);
            Assert.False(debug.SetValue(target,2));
            Assert.False(debug.SetValue(target with { Version = 1 },1));
            Assert.True(debug.SetValue(target,1));
            Assert.False(debug.SetValue(target,1));
            debug.Update(4);
            Assert.Null(debug.Take());
            Assert.NotNull(debug.Problem);
            Assert.False(debug.SetValue(target,1));
        }

        [Fact]
        public void Position_change_never_implies_traversing_skipped_edges()
        {
            var debug = new ScenarioDebugger();
            Assert.False(debug.MoveTo(2));
            debug.Update(1);
            Assert.True(debug.MoveTo(2));
            Assert.False(debug.MoveTo(1));
            Assert.Equal("move",debug.Take());
            debug.Observe(JsonNode.Parse(@"{'moves':1,'currentStepIndex':2,'history':[
                {'kind':'step','index':0},{'kind':'move','from':1,'index':2}]}".Replace('\'','"'))!.AsObject());
            Assert.Equal(2,debug.MovedTo);
            Assert.Empty(debug.TraversedAfterMove!);
            Assert.False(debug.CleanupComplete);
            debug.Observe(JsonNode.Parse(@"{'moves':1,'cleanupComplete':true,'history':[
                {'kind':'move','from':1,'index':2},{'kind':'step','index':2},{'kind':'step','index':3}]}".Replace('\'','"'))!.AsObject());
            Assert.Null(debug.MovedTo);
            Assert.Equal(2,Assert.Single(debug.TraversedAfterMove!));
            Assert.True(debug.CleanupComplete);
        }

        static int Calls(FakeMcpTransport transport) => transport.Sent.Count(m => McpClient.Str(m["method"]) == "tools/call");

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task Retest_discovery_requires_local_run_not_draft_write_and_never_offers_mutation_in_plan(bool allowLocalRun, bool allowDraftWrite)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun, allowDraftWrite);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench HCM", _ => { }, CancellationToken.None);

            var tools = manager.Tools.Cast<McpTool>().ToDictionary(t => t.ToolName);
            Assert.True(tools["tb_validate_draft"].IsReadOnly);
            Assert.True(tools["tb_import_native"].IsReadOnly);
            Assert.True(tools["tb_diagnose"].IsReadOnly);
            Assert.True(tools["tb_retest_plan"].IsReadOnly);
            Assert.False(tools.ContainsKey("unknown_tool"));
            Assert.Equal(allowLocalRun, tools.ContainsKey("tb_run_retest"));
            Assert.Equal(allowDraftWrite, tools.ContainsKey("tb_create_draft"));
            if (allowLocalRun) Assert.False(tools["tb_run_retest"].IsReadOnly);
            var plan = new ToolRegistry().AddProvider(manager).ForMode(AgentMode.Plan);
            Assert.Contains(plan, t => t.Name == "testbench_tb_retest_plan");
            Assert.Contains(plan, t => t.Name == "testbench_tb_import_native");
            Assert.DoesNotContain(plan, t => t.Name == "testbench_tb_run_retest");
            Assert.Equal(0, Calls(transport));
        }

        [Fact]
        public async Task Retest_requires_a_fresh_nonrememberable_human_confirmation_even_with_an_allow_rule()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench retest", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_retest");
            var rules = new[] { new PermissionRule(PermissionEngine.McpAction, "testbench/*", PermissionEffect.Allow) };

            var unapproved = await tool.Run(repo.Context(autoApprove: true, rules: rules), RetestArguments());
            Assert.True(unapproved.IsError);
            Assert.Equal(0, Calls(transport));

            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var context = repo.Context(autoApprove: true, prompt: prompt, rules: rules);
            Assert.False((await tool.Run(context, RetestArguments())).IsError);
            Assert.False((await tool.Run(context, RetestArguments())).IsError);
            Assert.Equal(2, prompt.Requests.Count);
            Assert.All(prompt.Requests, r =>
            {
                Assert.True(r.EveryTime);
                Assert.Equal(RememberApproval.Never, r.Remember);
                Assert.Contains("out/old/result.json", r.Preview);
            });
            Assert.Empty(context.Permissions.Approvals);
            Assert.Equal(2, Calls(transport));
        }

        [Fact]
        public async Task Retest_without_both_true_confirmation_flags_never_calls_server_or_prompts()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench retest", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_retest");
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(prompt: prompt);
            Assert.True((await tool.Run(context, RetestArguments(confirm: false))).IsError);
            Assert.True((await tool.Run(context, RetestArguments(resetConfirmed: false))).IsError);
            Assert.True((await tool.Run(context, new { confirm = true, resetConfirmed = "true" })).IsError);
            Assert.True((await tool.Run(context, new { confirm = true })).IsError);
            Assert.True((await tool.Run(context, new { priorResult = new string('a', 2500), confirm = true, resetConfirmed = true })).IsError);
            Assert.Empty(prompt.Requests);
            Assert.Equal(0, Calls(transport));
        }

        [Fact]
        public async Task Stale_retest_tool_is_refused_if_the_local_run_flag_is_no_longer_present()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench retest", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_retest");
            config.McpServers["testbench"].Args.Remove("--allow-local-run");
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            Assert.True((await tool.Run(repo.Context(prompt: prompt), RetestArguments())).IsError);
            Assert.Empty(prompt.Requests);
            Assert.Equal(0, Calls(transport));
        }

        [Fact]
        public async Task Denied_retest_and_server_failure_are_not_automatically_resent()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench retest", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_retest");
            var denied = new FixedApproval(ApprovalAnswer.No);
            Assert.True((await tool.Run(repo.Context(prompt: denied), RetestArguments())).IsError);
            Assert.Single(denied.Requests);
            Assert.Equal(0, Calls(transport));

            transport.Handler = (method, parameters) => method == "tools/call"
                ? throw new McpException("receipt unavailable; state unknown")
                : FakeMcpTransport.DefaultHandler(method, parameters);
            var accepted = new FixedApproval(ApprovalAnswer.Yes);
            var result = await tool.Run(repo.Context(prompt: accepted), RetestArguments());
            Assert.True(result.IsError);
            Assert.Contains("state unknown", result.Output);
            Assert.Equal(1, Calls(transport));
            Assert.Single(accepted.Requests);
        }


        const string GroupFingerprint = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

        static object GroupRunArguments(bool ungrouped) => ungrouped
            ? (object)new { profile = "profiles/demo.json", mode = "hcm", scenario = "H01", ungrouped = true, planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true }
            : new { profile = "profiles/demo.json", mode = "hcm", scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true };

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Group_derived_start_requires_fresh_nonrememberable_human_confirmation_even_with_a_broad_allow_rule(bool ungrouped)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench group", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_start");
            Assert.False(tool.IsReadOnly);
            Assert.DoesNotContain(new ToolRegistry().AddProvider(manager).ForMode(AgentMode.Plan), t => t.Name == tool.Name);
            var rules = new[] { new PermissionRule(PermissionEngine.McpAction, "testbench/*", PermissionEffect.Allow) };

            var unapproved = await tool.Run(repo.Context(autoApprove: true, rules: rules), GroupRunArguments(ungrouped));
            Assert.True(unapproved.IsError);
            Assert.Equal(0, Calls(transport));

            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var context = repo.Context(autoApprove: true, prompt: prompt, rules: rules);
            Assert.False((await tool.Run(context, GroupRunArguments(ungrouped))).IsError);
            Assert.False((await tool.Run(context, GroupRunArguments(ungrouped))).IsError);
            Assert.Equal(2, prompt.Requests.Count);
            Assert.All(prompt.Requests, r =>
            {
                Assert.True(r.EveryTime);
                Assert.Equal(RememberApproval.Never, r.Remember);
                Assert.Contains(GroupFingerprint, r.Preview);
                Assert.Contains("H01", r.Preview);
                Assert.Contains(ungrouped ? "ungrouped" : "Smoke", r.Preview);
            });
            Assert.Empty(context.Permissions.Approvals);
            Assert.Equal(2, Calls(transport));
        }

        [Fact]
        public async Task Partial_or_malformed_group_run_fields_are_refused_before_approval_or_server_call()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench group", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_start");
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(prompt: prompt);
            object[] invalid =
            {
                new { scenario = "H01", group = "Smoke", confirm = true, resetConfirmed = true },
                new { scenario = "H01", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = "", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = "Smoke", ungrouped = true, planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", ungrouped = false, planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", ungrouped = "true", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = (string?)null, planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", Group = "Smoke", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = "true" },
                new { scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, confirm = false, resetConfirmed = true },
                new { scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, confirm = true },
                new { group = "Smoke", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = "Smoke", planFingerprint = "short", confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = "Smoke", planFingerprint = new string('F', 64), confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, skipScenarioIds = "H02", confirm = true, resetConfirmed = true },
                new { scenario = "H01", skipScenarioIds = new[] { "H02" }, confirm = true, resetConfirmed = true },
                new { scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, skipScenarioIds = new[] { "" }, confirm = true, resetConfirmed = true },
                new { profile = new string('a', 2500), scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, confirm = true, resetConfirmed = true },
            };
            foreach (var args in invalid) Assert.True((await tool.Run(context, args)).IsError);
            Assert.Empty(prompt.Requests);
            Assert.Equal(0, Calls(transport));
        }

        [Fact]
        public async Task Group_run_is_refused_if_local_run_opt_in_was_removed()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench group", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_start");
            config.McpServers["testbench"].Args.Remove("--allow-local-run");
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            Assert.True((await tool.Run(repo.Context(prompt: prompt), GroupRunArguments(false))).IsError);
            Assert.Empty(prompt.Requests);
            Assert.Equal(0, Calls(transport));
        }

        [Fact]
        public async Task Group_run_denial_or_unknown_server_state_is_not_automatically_resent()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench group", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_start");
            var denied = new FixedApproval(ApprovalAnswer.No);
            Assert.True((await tool.Run(repo.Context(prompt: denied), GroupRunArguments(false))).IsError);
            Assert.Single(denied.Requests);
            Assert.Equal(0, Calls(transport));

            transport.Handler = (method, parameters) => method == "tools/call"
                ? throw new McpException("receipt unavailable; state unknown")
                : FakeMcpTransport.DefaultHandler(method, parameters);
            var accepted = new FixedApproval(ApprovalAnswer.Yes);
            var result = await tool.Run(repo.Context(prompt: accepted), GroupRunArguments(false));
            Assert.True(result.IsError);
            Assert.Contains("state unknown", result.Output);
            Assert.Equal(1, Calls(transport));
            Assert.Single(accepted.Requests);
        }

        [Fact]
        public async Task Legacy_single_case_start_without_group_fields_keeps_its_existing_permission_path()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench single case", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_start");
            var rules = new[] { new PermissionRule(PermissionEngine.McpAction, "testbench/*", PermissionEffect.Allow) };
            var result = await tool.Run(repo.Context(rules: rules), new { profile = "profiles/demo.json", mode = "hcm", scenario = "H01", confirm = true });
            Assert.False(result.IsError);
            Assert.False((await tool.Run(repo.Context(rules: rules), new { profile = "profiles/demo.json", mode = "hcm", scenario = "H01", confirm = true, resetConfirmed = true })).IsError);
            Assert.Equal(2, Calls(transport));
        }


        [Fact]
        public async Task Group_retest_with_incomplete_or_malformed_group_plan_fields_does_not_dispatch()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = TestBenchConfig(Install(pc), repo.Root, allowLocalRun: true);
            var transport = RetestServer();
            using var manager = new McpManager(config, repo.Root, _ => transport);
            await manager.PrepareAsync("TestBench group retest", _ => { }, CancellationToken.None);
            var tool = manager.Tools.Cast<McpTool>().Single(t => t.ToolName == "tb_run_retest");
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(prompt: prompt);
            Assert.True((await tool.Run(context, new { priorResult = "out/old/result.json", scenario = "H01", skipScenarioIds = new[] { "H02" }, confirm = true, resetConfirmed = true })).IsError);
            Assert.True((await tool.Run(context, new { priorResult = "out/old/result.json", scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, skipScenarioIds = "H02", confirm = true, resetConfirmed = true })).IsError);
            Assert.Empty(prompt.Requests);
            Assert.Equal(0, Calls(transport));

            var accepted = await tool.Run(context, new { priorResult = "out/old/result.json", scenario = "H01", group = "Smoke", planFingerprint = GroupFingerprint, skipScenarioIds = new[] { "H02" }, confirm = true, resetConfirmed = true });
            Assert.False(accepted.IsError);
            Assert.True(Assert.Single(prompt.Requests).EveryTime);
            Assert.Equal(1, Calls(transport));
        }


        [Theory]
        [InlineData("NexaTestBench.Console.exe")]
        [InlineData("NexaTestBench.Cli.exe")]
        public void Old_binary_without_marker_and_project_executable_are_never_launched(string name)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var old = pc.Write("old/" + name, "fixture");
            var config = new NexaConfig { TestBench = new TestBenchOptions { Executable = old } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, pc.Root, Array.Empty<string>());
            Assert.NotNull(config.McpServers["testbench"].BuiltIn!.Missing);
            Assert.Null(config.McpServers["testbench"].Command);
            var inside = repo.Write(name, "fixture");
            repo.Write("NexaTestBench.Mcp.v1", "NexaTestBench.Mcp.v1");
            config = new NexaConfig { TestBench = new TestBenchOptions { Executable = inside } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, pc.Root, Array.Empty<string>());
            Assert.NotNull(config.McpServers["testbench"].BuiltIn!.Missing);
            Assert.Null(config.McpServers["testbench"].Command);
        }

        [Theory]
        [InlineData("NexaTestBench.Console.exe")]
        [InlineData("NexaTestBench.Cli.exe")]
        public void Explicit_mcp_alias_is_not_replaced_by_builtin(string name)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc, name: name);
            var explicitServer = new McpServerOptions { Command = exe, Args = new List<string> { "mcp", "--root", repo.Root } };
            var config = new NexaConfig();
            config.McpServers["work"] = explicitServer;
            BuiltInMcpRegistry.AddTo(config, repo.Root, Path.GetDirectoryName(exe), Array.Empty<string>());
            Assert.Same(explicitServer, config.McpServers["work"]);
            Assert.False(config.McpServers.ContainsKey("testbench"));
            Assert.Equal("work", BuiltInMcpRegistry.FindConfiguredName(config, "testbench"));
        }

        [Fact]
        public void Repository_cannot_enable_execution_or_direct_an_installation()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var user = pc.Write("config.json", "{\"testBench\":{\"enabled\":false,\"allowLocalRun\":false,\"allowDraftWrite\":false}}");
            repo.Write("nexacoder.json", "{\"testBench\":{\"enabled\":true,\"allowLocalRun\":true,\"allowDraftWrite\":true,\"executable\":\"untrusted.exe\"}}");
            var config = NexaConfig.LoadDraft(repo.Root, null, user, null, null);
            Assert.False(config.TestBench.Enabled);
            Assert.False(config.TestBench.AllowLocalRun);
            Assert.False(config.TestBench.AllowDraftWrite);
            Assert.Null(config.TestBench.Executable);
        }

        [Fact]
        public void Dedicated_editor_saves_work_opt_in_only_to_owner_file()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc);
            var user = pc.Write("config.yaml", "agent:\n  maxSteps: 42\n");
            var editor = McpSettingsEditor.Open(repo.Root, null, "testbench", true, false, Path.ChangeExtension(user, ".json"));
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            values["executable"] = exe;
            values["allowLocalRun"] = "true";
            Assert.True(editor.Save(values));
            var config = NexaConfig.LoadDraft(repo.Root, null, Path.ChangeExtension(user, ".json"), null, null);
            Assert.True(config.TestBench.AllowLocalRun);
            Assert.Equal(exe, config.TestBench.Executable);
            Assert.Equal(42, config.Agent.MaxSteps);
        }
        [Fact]
        public void TemplateExportRefusesStaleOrMissingReceipt()
        {
            const string request="[{\"template\":\"cognex\",\"version\":\"1.0.0\",\"runner\":\"testbench.label.tcp\",\"name\":\"A\"}]";
            var package=JsonNode.Parse("{\"schema\":\"nexa-process-library/1\",\"runner\":\"testbench.label.tcp\",\"templates\":[{\"template\":\"cognex\",\"version\":\"1.0.0\"}]}")!;
            var instances=new JsonArray(new JsonObject{["id"]="instance-one",["profileJson"]="{\"id\":\"instance-one\"}"});
            var preview=new JsonObject{["saved"]=false,["executed"]=false,["package"]=package,["instances"]=instances,
                ["requestRevision"]=TemplatePackage.Digest(request),["catalogRevision"]=new string('a',64)};
            preview["previewRevision"]=TemplatePackage.Receipt(preview);
            Assert.Contains("cognex",TemplatePackage.Export(request,preview,new string('a',64)));
            Assert.Throws<InvalidDataException>(()=>TemplatePackage.Export(request,preview,new string('c',64)));
            Assert.Throws<InvalidDataException>(()=>TemplatePackage.Export(request.Replace("\"A\"","\"B\""),preview));
            preview["previewRevision"]=new string('b',64);
            Assert.Throws<InvalidDataException>(()=>TemplatePackage.Export(request,preview));
            preview.Remove("requestRevision");
            Assert.Throws<InvalidDataException>(()=>TemplatePackage.Export(request,preview));
        }
    }
}