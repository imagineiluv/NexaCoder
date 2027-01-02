using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaSwarmer.Core
{
    public enum RunProvenance { Unclassified, Synthetic, OperationalDeclared }
    public enum RunOutcome { Passed, Failed, Interrupted, Cancelled, Unmeasured }

    public sealed class PerformanceQuery
    {
        public DateTimeOffset? FromUtc { get; set; }
        public DateTimeOffset? ToUtc { get; set; }
        public string? ProjectId { get; set; }
        public Stage? Role { get; set; }
        public string? Model { get; set; }
        public RunProvenance? Provenance { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; } = 50;
        internal (DateTimeOffset From, DateTimeOffset To) Bounds()
        {
            var to = (ToUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var from = (FromUtc ?? to.AddDays(-30)).ToUniversalTime();
            if (to <= from || to - from > TimeSpan.FromDays(90) || Offset < 0 || Offset > 5000 || Limit < 1 || Limit > 100 ||
                (ProjectId != null && !Regex.IsMatch(ProjectId, @"\A[a-zA-Z0-9_-]{1,64}\z")) ||
                (Model != null && (Model.Length > 256 || Model.Any(char.IsControl))) ||
                (Role.HasValue && !PerformanceProjection.IsExecutionRole(Role.Value)) ||
                (Provenance.HasValue && !Enum.IsDefined(typeof(RunProvenance), Provenance.Value)))
                throw new ArgumentException("Invalid performance filter or date window.");
            return (from,to);
        }
    }
    public sealed class PerformanceRun
    {
        public string JobId { get; set; } = "";
        public string? ExecutionId { get; set; }
        public string ProjectId { get; set; } = "";
        public Stage Role { get; set; }
        public string? ConfiguredModel { get; set; }
        public string? ProfileRevision { get; set; }
        public RunProvenance Provenance { get; set; }
        public DateTimeOffset AtUtc { get; set; }
        public RunOutcome Outcome { get; set; }
        public long? PromptTokens { get; set; }
        public long? CompletionTokens { get; set; }
        public long? ElapsedMilliseconds { get; set; }
        public bool? FirstQaPassed { get; set; }
        public bool? FinalQaPassed { get; set; }
        internal PerformanceRun Copy() => (PerformanceRun)MemberwiseClone();
    }
    public sealed class PerformanceGroup
    {
        public Stage Role { get; set; }
        public string? ConfiguredModel { get; set; }
        public string? ProfileRevision { get; set; }
        public RunProvenance Provenance { get; set; }
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Interrupted { get; set; }
        public int Cancelled { get; set; }
        public int Unmeasured { get; set; }
        public int TokenMeasured { get; set; }
        public int TokenPartial { get; set; }
        public long? PromptTokens { get; set; }
        public long? CompletionTokens { get; set; }
        public int DurationSamples { get; set; }
        public double? MedianMilliseconds { get; set; }
        public double? P95Milliseconds { get; set; }
        public int FirstQaPassed { get; set; }
        public int FirstQaFailed { get; set; }
        public int FinalQaPassed { get; set; }
        public int FinalQaFailed { get; set; }
    }
    public class PerformancePage
    {
        public DateTimeOffset FromUtc { get; set; }
        public DateTimeOffset ToUtc { get; set; }
        public int SampleCount { get; set; }
        public bool Truncated { get; set; }
        public int MatchedCount { get; set; }
        public int Total { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; }
    }
    public sealed class PerformanceRunsPage : PerformancePage
    {
        public PerformanceRun[] Rows { get; set; } = Array.Empty<PerformanceRun>();
    }
    public sealed class PerformanceSummaryPage : PerformancePage
    {
        public PerformanceGroup[] Groups { get; set; } = Array.Empty<PerformanceGroup>();
    }

    public static class PerformanceProjection
    {
        const int MaxSample = 5000;
        public static bool IsExecutionRole(Stage stage) => stage == Stage.Test || ProjectProfile.IsModelRole(stage);
        static bool Owned(StageEvent e) => Guid.TryParseExact(e.ExecutionId,"N",out _);
        static string? ModelLabel(string? value) => value != null && value.Length <= 256 &&
            Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._/-]*\z") && !value.Contains("..") ? value : null;
        static string? RevisionLabel(string? value) => TestEvidence.IsDigest(value) ? value : null;
        static long? Measurement(long? value) => value.HasValue && value >= 0 && value <= 1000000000L ? value : null;
        static RunOutcome Outcome(StageEvent e, bool unique)
        {
            if (!unique || !Owned(e) || e.Result == null) return RunOutcome.Unmeasured;
            if (e.Outcome == RunOutcome.Interrupted || e.Outcome == RunOutcome.Cancelled || e.Outcome == RunOutcome.Unmeasured) return e.Outcome.Value;
            if (e.Stage == Stage.Test && e.Result.Success && (e.Result.ExitCode != 0 || e.Result.Tests <= 0 || e.Result.FailedTests != 0 ||
                e.Result.SkippedTests != 0 || string.IsNullOrWhiteSpace(e.Result.EvidencePath) || !JobStore.IsCommit(e.Result.CandidateSha) || !TestEvidence.IsDigest(e.Result.EvidenceSha256))) return RunOutcome.Unmeasured;
            return e.Result.Success ? RunOutcome.Passed : RunOutcome.Failed;
        }
        static bool Complete(RunOutcome o) => o == RunOutcome.Passed || o == RunOutcome.Failed;

        static IEnumerable<PerformanceRun> ForJob(Job j)
        {
            // Execution ownership occurs at most once. Ambiguous duplicate receipts may not count as success or failure.
            var history = j.History ?? new List<StageEvent>();
            var counts = history.Where(e => e != null && Owned(e)).GroupBy(e => e.ExecutionId!,StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.OrdinalIgnoreCase);
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var developers = history.Select((e,i)=>(Event:e,Index:i)).Where(x=>x.Event?.Stage==Stage.Develop).Select(x=>x.Index).ToArray();
            for (int i=0;i<history.Count;i++)
            {
                var e=history[i];
                if (e==null || !IsExecutionRole(e.Stage)) continue;
                bool owned=Owned(e);
                if (owned && !emitted.Add(e.ExecutionId!)) continue;
                bool unique=owned && counts[e.ExecutionId!]==1;
                var outcome=Outcome(e,unique);
                // Admission snapshot is authoritative. Old completed receipts may show the historical Worker configured model.
                string? model=null;
                if (ProjectProfile.IsModelRole(e.Stage))
                    model = j.ConfiguredModels != null && j.ConfiguredModels.TryGetValue(e.Stage,out var captured)
                        ? ModelLabel(captured) : Complete(outcome) ? ModelLabel(e.Result.RoleModel) : null;
                var row=new PerformanceRun { JobId=j.Id, ExecutionId=owned?e.ExecutionId:null, ProjectId=j.ProjectId, Role=e.Stage,
                    ProfileRevision=RevisionLabel(j.ProfileRevision), ConfiguredModel=model,
                    Provenance=j.Provenance.HasValue && Enum.IsDefined(typeof(RunProvenance),j.Provenance.Value)?j.Provenance.Value:RunProvenance.Unclassified,
                    Outcome=outcome, AtUtc=e.AtUtc.ToUniversalTime(),
                    PromptTokens=Complete(outcome)&&ProjectProfile.IsModelRole(e.Stage)?Measurement(e.Result.PromptTokens):null,
                    CompletionTokens=Complete(outcome)&&ProjectProfile.IsModelRole(e.Stage)?Measurement(e.Result.CompletionTokens):null,
                    ElapsedMilliseconds=Complete(outcome)?Measurement(e.Result.ElapsedMilliseconds):null };
                // The QA must immediately follow this exact owned developer generation and refer to its candidate.
                if (e.Stage==Stage.Develop && outcome==RunOutcome.Passed && JobStore.IsCommit(e.Result.CandidateSha) && i+1<history.Count)
                {
                    var qa=history[i+1];
                    if(qa!=null && qa.Stage==Stage.Test && Owned(qa) && counts[qa.ExecutionId!]==1 &&
                        history.Skip(i+1).TakeWhile(x=>x?.Stage!=Stage.Develop).Count(x=>x?.Stage==Stage.Test)==1 &&
                        qa.Result!=null && JobStore.IsCommit(qa.Result.CandidateSha) && qa.Result.CandidateSha==e.Result.CandidateSha)
                    {
                        var q=Outcome(qa,true);
                        if(Complete(q))
                        {
                            if(i==developers.FirstOrDefault()) row.FirstQaPassed=q==RunOutcome.Passed;
                            // Final candidate is only meaningful for an actual terminal decision on the last generation.
                            if(i==developers.LastOrDefault() && j.CandidateSha==e.Result.CandidateSha &&
                                (j.Stage==Stage.Approved || j.Stage==Stage.AwaitingApproval || j.Stage==Stage.Failed) &&
                                (q==RunOutcome.Failed || j.VerifiedSha==e.Result.CandidateSha))
                                row.FinalQaPassed=q==RunOutcome.Passed;
                        }
                    }
                }
                yield return row;
            }
        }

        sealed class NewestFirst : IComparer<(PerformanceRun Row,long Ordinal)>
        {
            public int Compare((PerformanceRun Row,long Ordinal) a,(PerformanceRun Row,long Ordinal) b)
            {
                int c=b.Row.AtUtc.CompareTo(a.Row.AtUtc); if(c!=0)return c;
                c=StringComparer.Ordinal.Compare(a.Row.JobId,b.Row.JobId); if(c!=0)return c;
                c=StringComparer.Ordinal.Compare(a.Row.ExecutionId,b.Row.ExecutionId); return c!=0?c:a.Ordinal.CompareTo(b.Ordinal);
            }
        }
        internal static (PerformanceRun[] Rows,int Matched,DateTimeOffset From,DateTimeOffset To) Sample(IEnumerable<Job> jobs,PerformanceQuery q)
        {
            var bounds=q.Bounds();
            var sample=new SortedSet<(PerformanceRun Row,long Ordinal)>(new NewestFirst());
            int matched=0; long ordinal=0;
            foreach(var job in jobs)
            {
                if(q.ProjectId!=null && !StringComparer.OrdinalIgnoreCase.Equals(job.ProjectId,q.ProjectId))continue;
                foreach(var row in ForJob(job))
                {
                    if(row.AtUtc<bounds.From || row.AtUtc>=bounds.To || (q.Role.HasValue && row.Role!=q.Role) ||
                        (q.Model!=null && !StringComparer.Ordinal.Equals(q.Model,row.ConfiguredModel)) ||
                        (q.Provenance.HasValue && row.Provenance!=q.Provenance))continue;
                    matched++; sample.Add((row,ordinal++));
                    if(sample.Count>MaxSample)sample.Remove(sample.Max);
                }
            }
            return (sample.Select(x=>x.Row).ToArray(),matched,bounds.From,bounds.To);
        }
        static void Fill(PerformancePage page, PerformanceQuery q, (PerformanceRun[] Rows,int Matched,DateTimeOffset From,DateTimeOffset To) s,int total)
        { page.FromUtc=s.From;page.ToUtc=s.To;page.SampleCount=s.Rows.Length;page.MatchedCount=s.Matched;page.Truncated=s.Matched>s.Rows.Length;page.Total=total;page.Offset=q.Offset;page.Limit=q.Limit; }

        public static PerformanceRunsPage Runs(IEnumerable<Job> jobs,PerformanceQuery q) => Runs(Sample(jobs,q),q);
        internal static PerformanceRunsPage Runs((PerformanceRun[] Rows,int Matched,DateTimeOffset From,DateTimeOffset To) s,PerformanceQuery q)
        {
            var page=new PerformanceRunsPage{Rows=s.Rows.Skip(q.Offset).Take(q.Limit).Select(r=>r.Copy()).ToArray()};
            Fill(page,q,s,s.Rows.Length);return page;
        }
        static long? SumKnown(IEnumerable<long?> values)
        { var measured=values.Where(v=>v.HasValue).Select(v=>v!.Value).ToArray();return measured.Length==0?(long?)null:measured.Sum(); }
        public static PerformanceSummaryPage Summary(IEnumerable<Job> jobs,PerformanceQuery q) => Summary(Sample(jobs,q),q);
        internal static PerformanceSummaryPage Summary((PerformanceRun[] Rows,int Matched,DateTimeOffset From,DateTimeOffset To) s,PerformanceQuery q)
        {
            var groups=s.Rows.GroupBy(x=>(x.Role,x.ConfiguredModel,x.ProfileRevision,x.Provenance))
                .OrderBy(x=>x.Key.Role).ThenBy(x=>x.Key.ConfiguredModel,StringComparer.Ordinal).ThenBy(x=>x.Key.ProfileRevision,StringComparer.Ordinal).ThenBy(x=>x.Key.Provenance)
                .Select(x=>{
                    var rows=x.ToArray();var durations=rows.Where(r=>r.ElapsedMilliseconds.HasValue).Select(r=>r.ElapsedMilliseconds!.Value).OrderBy(v=>v).ToArray();
                    double? median=durations.Length==0?(double?)null:durations.Length%2==1?(double)durations[durations.Length/2]:
                        (durations[durations.Length/2-1]+durations[durations.Length/2])/2d;
                    return new PerformanceGroup { Role=x.Key.Role,ConfiguredModel=x.Key.ConfiguredModel,ProfileRevision=x.Key.ProfileRevision,Provenance=x.Key.Provenance,
                        Passed=rows.Count(r=>r.Outcome==RunOutcome.Passed),Failed=rows.Count(r=>r.Outcome==RunOutcome.Failed),Interrupted=rows.Count(r=>r.Outcome==RunOutcome.Interrupted),
                        Cancelled=rows.Count(r=>r.Outcome==RunOutcome.Cancelled),Unmeasured=rows.Count(r=>r.Outcome==RunOutcome.Unmeasured),
                        TokenMeasured=rows.Count(r=>r.PromptTokens.HasValue&&r.CompletionTokens.HasValue),TokenPartial=rows.Count(r=>r.PromptTokens.HasValue^r.CompletionTokens.HasValue),
                        PromptTokens=SumKnown(rows.Select(r=>r.PromptTokens)),CompletionTokens=SumKnown(rows.Select(r=>r.CompletionTokens)),
                        DurationSamples=durations.Length,MedianMilliseconds=median,P95Milliseconds=durations.Length==0?(double?)null:durations[(int)Math.Ceiling(durations.Length*.95)-1],
                        FirstQaPassed=rows.Count(r=>r.FirstQaPassed==true),FirstQaFailed=rows.Count(r=>r.FirstQaPassed==false),
                        FinalQaPassed=rows.Count(r=>r.FinalQaPassed==true),FinalQaFailed=rows.Count(r=>r.FinalQaPassed==false) };
                }).ToArray();
            var page=new PerformanceSummaryPage{Groups=groups.Skip(q.Offset).Take(q.Limit).ToArray()};
            Fill(page,q,s,groups.Length);return page;
        }
    }
}
