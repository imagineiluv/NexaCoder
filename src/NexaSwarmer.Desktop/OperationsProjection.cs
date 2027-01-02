using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaSwarmer.Desktop
{
    // Versioned API wire projections. No worker or job-store access from the UI.
    public sealed class WorkflowDependencyDraft
    {
        public string NodeId { get; set; } = "";
        public string Kind { get; set; } = "orderOnly";
    }
    public sealed class WorkflowNodeDraft
    {
        public string Id { get; set; } = "";
        public string ProjectId { get; set; } = "";
        public string Goal { get; set; } = "";
        public string? ProfileRevision { get; set; }
        public List<WorkflowDependencyDraft> Dependencies { get; set; } = new List<WorkflowDependencyDraft>();
        public string Requires => string.Join(", ", Dependencies.Select(x => x.NodeId + (x.Kind == "requiresIntegratedCandidate" ? " (integration)" : "")));
    }
    public sealed class WorkflowTemplateDto
    {
        public string Id { get; set; } = "";
        public int Revision { get; set; }
        public string Name { get; set; } = "";
        public string Provenance { get; set; } = "unclassified";
        public DateTimeOffset CreatedUtc { get; set; }
        public WorkflowNodeDraft[] Nodes { get; set; } = Array.Empty<WorkflowNodeDraft>();
        public string Label => Name + " / v" + Revision + " / " + Provenance;
    }
    public sealed class OccurrenceDto
    {
        public string Id { get; set; } = "";
        public string TemplateId { get; set; } = "";
        public int TemplateRevision { get; set; }
        public string? ScheduleId { get; set; }
        public int? Sequence { get; set; }
        public DateTimeOffset DueUtc { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public string State { get; set; } = "";
        public string? Reason { get; set; }
        public Dictionary<string,string> NodeJobs { get; set; } = new Dictionary<string,string>();
        public Dictionary<string,string> NodeStatuses { get; set; } = new Dictionary<string,string>();
    }
    public sealed class ScheduleDto
    {
        public string Id { get; set; } = "";
        public int Version { get; set; }
        public string TemplateId { get; set; } = "";
        public int TemplateRevision { get; set; }
        public DateTimeOffset StartUtc { get; set; }
        public int IntervalMinutes { get; set; }
        public int MaxOccurrences { get; set; }
        public int GraceMinutes { get; set; }
        public int NextSequence { get; set; }
        public bool Enabled { get; set; }
        public string? Reason { get; set; }
        public string Mode => Enabled ? "Enabled" : "Disabled";
    }
    public sealed class PerformanceGroupDto
    {
        public string Role { get; set; } = "";
        public string ConfiguredModel { get; set; } = "";
        public string ProfileRevision { get; set; } = "";
        public string Provenance { get; set; } = "";
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Interrupted { get; set; }
        public int Cancelled { get; set; }
        public int Unmeasured { get; set; }
        public int TokenMeasured { get; set; }
        public int TokenPartial { get; set; }
        public decimal? PromptTokens { get; set; }
        public decimal? CompletionTokens { get; set; }
        public int DurationSamples { get; set; }
        public double? MedianMilliseconds { get; set; }
        public double? P95Milliseconds { get; set; }
        public int FirstQaPassed { get; set; }
        public int FirstQaFailed { get; set; }
        public int FinalQaPassed { get; set; }
        public int FinalQaFailed { get; set; }
        public string ConfiguredModelLabel => string.IsNullOrWhiteSpace(ConfiguredModel) ? "Not reported" : ConfiguredModel;
        public string Outcome => OperationsProjection.Rate(Passed,Failed);
        public string Other => Interrupted + " / " + Cancelled + " / " + Unmeasured;
        public string Tokens => (PromptTokens?.ToString("N0",CultureInfo.InvariantCulture) ?? "?") + " / " + (CompletionTokens?.ToString("N0",CultureInfo.InvariantCulture) ?? "?");
        public string TokenCoverage => TokenMeasured + " complete / " + TokenPartial + " partial";
        public string Duration => DurationSamples == 0 || !MedianMilliseconds.HasValue || !P95Milliseconds.HasValue ? "Not measured" : (MedianMilliseconds.Value/1000).ToString("0.0",CultureInfo.InvariantCulture) + " / " + (P95Milliseconds.Value/1000).ToString("0.0",CultureInfo.InvariantCulture) + " s (n=" + DurationSamples + ")";
        public string FirstQa => OperationsProjection.Rate(FirstQaPassed,FirstQaFailed);
        public string FinalQa => OperationsProjection.Rate(FinalQaPassed,FinalQaFailed);
        public string SampleWarning => Passed+Failed < 10 ? "Low sample" : "";
        public string RevisionLabel => string.IsNullOrEmpty(ProfileRevision) ? "Unknown revision" : ProfileRevision.Substring(0,Math.Min(10,ProfileRevision.Length));
    }
    public sealed class PerformanceRunDto
    {
        public string JobId { get; set; } = "";
        public string? ExecutionId { get; set; }
        public string ProjectId { get; set; } = "";
        public string Role { get; set; } = "";
        public string? ConfiguredModel { get; set; }
        public string? ProfileRevision { get; set; }
        public string Provenance { get; set; } = "";
        public DateTimeOffset AtUtc { get; set; }
        public string Outcome { get; set; } = "";
        public long? PromptTokens { get; set; }
        public long? CompletionTokens { get; set; }
        public long? ElapsedMilliseconds { get; set; }
        public bool? FirstQaPassed { get; set; }
        public bool? FinalQaPassed { get; set; }
        public string ConfiguredModelLabel => string.IsNullOrWhiteSpace(ConfiguredModel) ? "Not reported" : ConfiguredModel!;
        public string Usage => (PromptTokens?.ToString() ?? "?") + " / " + (CompletionTokens?.ToString() ?? "?");
        public string Duration => ElapsedMilliseconds.HasValue ? (ElapsedMilliseconds.Value / 1000.0).ToString("0.0",CultureInfo.InvariantCulture) + " s" : "?";
    }
    public sealed class PerformancePageDto
    {
        public DateTimeOffset FromUtc { get; set; }
        public DateTimeOffset ToUtc { get; set; }
        public int SampleCount { get; set; }
        public int MatchedCount { get; set; }
        public bool Truncated { get; set; }
        public int Total { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; }
        public PerformanceGroupDto[] Groups { get; set; } = Array.Empty<PerformanceGroupDto>();
        public PerformanceRunDto[] Rows { get; set; } = Array.Empty<PerformanceRunDto>();
    }
    public sealed class ProposalDraftDto
    {
        public string Name { get; set; } = "";
        public WorkflowNodeDraft[] Nodes { get; set; } = Array.Empty<WorkflowNodeDraft>();
        public string? ExpectedConfigRevision { get; set; }
        public string? TemplateId { get; set; }
        public int? ExpectedRevision { get; set; }
        public string? Provenance { get; set; }
    }
    public sealed class WorkflowProposalDto
    {
        public string Id { get; set; } = "";
        public string State { get; set; } = "";
        public DateTimeOffset CreatedUtc { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
        public string ExpectedConfigRevision { get; set; } = "";
        public string? ConfiguredModel { get; set; }
        public ProposalDraftDto? Draft { get; set; }
        public string? ErrorCode { get; set; }
    }
    public static class OperationsProjection
    {
        public static string? Validate(IReadOnlyList<WorkflowNodeDraft> nodes)
        {
            if (nodes.Count < 1 || nodes.Count > 32) return "Workflow must contain 1-32 nodes.";
            if (nodes.Any(n => n.Id == null || !Regex.IsMatch(n.Id, @"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant) || string.IsNullOrWhiteSpace(n.ProjectId) || string.IsNullOrWhiteSpace(n.Goal) || n.Goal.Length > 16000))
                return "Each node needs an ASCII ID (1-64 letters, numbers, _ or -), project and goal.";
            if (nodes.Select(n => n.Id).Distinct(StringComparer.Ordinal).Count() != nodes.Count) return "Duplicate node ID.";
            if (nodes.Sum(n => n.Dependencies.Count) > 128) return "Dependency limit is 128.";
            var map = nodes.ToDictionary(n => n.Id,StringComparer.Ordinal);
            foreach(var n in nodes)
            {
                if (n.Dependencies.Select(x=>x.NodeId).Distinct(StringComparer.Ordinal).Count()!=n.Dependencies.Count) return "Duplicate dependency.";
                if (n.Dependencies.Any(d => !map.ContainsKey(d.NodeId) || d.NodeId==n.Id || (d.Kind!="orderOnly" && d.Kind!="requiresIntegratedCandidate"))) return "Unknown or invalid dependency.";
            }
            var visiting=new HashSet<string>(StringComparer.Ordinal); var done=new HashSet<string>(StringComparer.Ordinal);
            bool Visit(string id)
            {
                if(done.Contains(id))return true;
                if(!visiting.Add(id))return false;
                if(map[id].Dependencies.Any(x=>!Visit(x.NodeId)))return false;
                visiting.Remove(id);done.Add(id);return true;
            }
            return nodes.All(n=>Visit(n.Id)) ? null : "Dependency cycle detected.";
        }
        public static string[][] Topology(IReadOnlyList<WorkflowNodeDraft> nodes)
        {
            if(Validate(nodes)!=null)return Array.Empty<string[]>();
            var completed=new HashSet<string>(StringComparer.Ordinal);
            var result=new List<string[]>();
            while(completed.Count<nodes.Count)
            {
                var level=nodes.Where(n=>!completed.Contains(n.Id) && n.Dependencies.All(d=>completed.Contains(d.NodeId)))
                    .Select(n=>n.Id).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
                if(level.Length==0)return Array.Empty<string[]>();
                result.Add(level);foreach(var id in level)completed.Add(id);
            }
            return result.ToArray();
        }
        public static string? ValidateProposal(ProposalDraftDto? draft,string expectedConfigRevision,IEnumerable<string> allowlist)
        {
            if(draft==null || string.IsNullOrWhiteSpace(expectedConfigRevision) || draft.ExpectedConfigRevision!=expectedConfigRevision ||
                draft.TemplateId!=null || draft.ExpectedRevision.HasValue || (draft.Provenance!=null && !string.Equals(draft.Provenance,"unclassified",StringComparison.OrdinalIgnoreCase)))
                return "Proposal is not a fresh draft for the reviewed configuration.";
            if(string.IsNullOrWhiteSpace(draft.Name)||draft.Name.Trim().Length>128)return "Proposal has an invalid name.";
            var allowed=new HashSet<string>(allowlist,StringComparer.Ordinal);
            if(draft.Nodes==null || draft.Nodes.Any(n=>n==null || !allowed.Contains(n.ProjectId)))return "Proposal includes a project outside the allowlist.";
            if(draft.Nodes.Any(n=>n.Dependencies==null || n.Dependencies.Any(d=>d==null)))return "Proposal dependencies are invalid.";
            return Validate(draft.Nodes);
        }
        public static IEnumerable<DateTimeOffset> Preview(DateTimeOffset start, int intervalMinutes, int count)
        {
            if(intervalMinutes<5 || intervalMinutes>43200 || count<1 || count>100)yield break;
            for(int i=0;i<Math.Min(3,count);i++) yield return start.ToUniversalTime().AddMinutes((long)i*intervalMinutes);
        }
        public static string Rate(int passed,int failed)
        {
            long total=(long)passed+failed;
            return passed<0 || failed<0 || total==0 ? "Not measured" : (100.0*passed/total).ToString("0.0",CultureInfo.InvariantCulture)+"% ("+passed+"/"+total+")";
        }
    }
}