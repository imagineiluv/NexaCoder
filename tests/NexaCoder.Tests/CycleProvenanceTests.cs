using System;
using System.IO;
using System.Text.Json.Nodes;
using NexaCoder.Core.Mcp;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class CycleProvenanceTests
    {
        private static JsonObject Stats(double time,string? source=null)
        {
            var result=new JsonObject {["version"]="v1",["functionalPass"]=true,["count"]=3,["timed"]=3,
                ["failed"]=0,["incomplete"]=0,["excluded"]=0,["cancelled"]=0,["medianUs"]=time};
            if(source!=null)result["source"]=source;
            return result;
        }

        [Fact]
        public void Legacy_unknown_and_mixed_receipts_cannot_claim_optimization()
        {
            var report=new JsonObject{["baseline"]=Stats(1000),["candidate"]=Stats(800),["changePercent"]=-20d,["limitations"]=new JsonArray()};
            Assert.DoesNotContain("-20%",CycleReview.Describe(report));
            report["baseline"]=Stats(1000,"synthetic");
            report["candidate"]=Stats(800,"measured-loopback");
            Assert.DoesNotContain("-20%",CycleReview.Describe(report));
            report["candidate"]=Stats(800,"synthetic");
            string result=CycleReview.Describe(report);
            Assert.Contains("-20%",result);
            Assert.Contains("synthetic",result);
            report["baseline"]=Stats(1000,"measured-loopback");
            report["candidate"]=Stats(800,"measured-loopback");
            Assert.Contains("measured-loopback",CycleReview.Describe(report));
            report["baseline"]=Stats(1000,"unrecognized");
            Assert.Throws<InvalidDataException>(()=>CycleReview.Describe(report));
        }
        [Fact]
        public void Trace_and_distribution_keep_unknown_as_unknown()
        {
            var row=new JsonObject{["id"]="A",["device"]="PLC",["kind"]="Processing",["startUs"]=0L,["endUs"]=5L,
                ["durationUs"]=5L,["joinWaitUs"]=0L,["readyDelayUs"]=0L,["onCriticalPath"]=true};
            var trace=new JsonObject{["elapsedUs"]=5L,["verdict"]="Pass",["eligible"]=true,["timeline"]=new JsonArray(row)};
            Assert.Equal("unknown",new CycleTimeline(trace).Source);
            trace["source"]="synthetic";
            Assert.Equal("synthetic",new CycleTimeline(trace).Source);
            trace["source"]="injected";
            Assert.Throws<InvalidDataException>(()=>new CycleTimeline(trace));
            var batch=new JsonObject{["scenario"]="A",["version"]="v1",["timed"]=1,["repetitions"]=1,
                ["rounds"]=new JsonArray(new JsonObject{["verdict"]="Pass",["elapsedUs"]=5L}),["nodes"]=new JsonArray()};
            Assert.Equal("unknown",new CycleBreakdown(batch).Source);
            batch["source"]="measured-loopback";
            Assert.Equal("measured-loopback",new CycleBreakdown(batch).Source);
            Assert.Contains("measured-loopback",new CycleBreakdown(batch).Heading);
        }
    }
}
