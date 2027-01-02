using System;
using System.Collections.Generic;

namespace NexaSwarmer.Core
{
    public enum WorkflowDependencyKind { OrderOnly, RequiresIntegratedCandidate }
    public sealed class WorkflowDependency
    {
        public string NodeId { get; set; } = "";
        public WorkflowDependencyKind Kind { get; set; }
    }
    public sealed class WorkflowNode
    {
        public string Id { get; set; } = "";
        public string ProjectId { get; set; } = "";
        public string Goal { get; set; } = "";
        public string ProfileRevision { get; set; } = "";
        public bool RequiresQaPlan { get; set; }
        public Dictionary<Stage,string>? ConfiguredModels { get; set; }
        public List<WorkflowDependency> Dependencies { get; set; } = new List<WorkflowDependency>();
    }
    public sealed class WorkflowTemplate
    {
        public string Id { get; set; } = "";
        public int Revision { get; set; }
        public string Name { get; set; } = "";
        public DateTimeOffset CreatedUtc { get; set; }
        public RunProvenance? Provenance { get; set; }
        public List<WorkflowNode> Nodes { get; set; } = new List<WorkflowNode>();
    }
    public sealed class SaveWorkflowTemplateRequest
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ExpectedConfigRevision { get; set; }
        public string? TemplateId { get; set; }
        public int? ExpectedRevision { get; set; }
        public string Name { get; set; } = "";
        public RunProvenance? Provenance { get; set; }
        public List<WorkflowNode> Nodes { get; set; } = new List<WorkflowNode>();
    }
    public sealed class RunWorkflowTemplateRequest
    {
        public string TemplateId { get; set; } = "";
        public int Revision { get; set; }
        public string RequestId { get; set; } = "";
        public bool Confirmed { get; set; }
    }
    public sealed class WorkflowSchedule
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
        public int? AcknowledgedFailureSequence { get; set; }
        public bool Enabled { get; set; }
        public string? Reason { get; set; }
    }
    public sealed class CreateWorkflowScheduleRequest
    {
        public string TemplateId { get; set; } = "";
        public int Revision { get; set; }
        public DateTimeOffset StartUtc { get; set; }
        public int IntervalMinutes { get; set; }
        public int MaxOccurrences { get; set; }
        public int GraceMinutes { get; set; } = 5;
        public bool Confirmed { get; set; }
    }
    public sealed class SetWorkflowScheduleEnabledRequest
    {
        public int ExpectedVersion { get; set; }
        public bool Enabled { get; set; }
        public bool Confirmed { get; set; }
    }
    public sealed class WorkflowOccurrence
    {
        public string Id { get; set; } = "";
        public string TemplateId { get; set; } = "";
        public int TemplateRevision { get; set; }
        public string? ScheduleId { get; set; }
        public int? Sequence { get; set; }
        public DateTimeOffset DueUtc { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public string State { get; set; } = "queued";
        public string? Reason { get; set; }
        public Dictionary<string,string> NodeJobs { get; set; } = new Dictionary<string,string>(StringComparer.Ordinal);
        public Dictionary<string,string> NodeStatuses { get; set; } = new Dictionary<string,string>(StringComparer.Ordinal);
    }
    public sealed class WorkflowAdmission
    {
        public bool Allowed { get; set; }
        public string? RequiredBaseSha { get; set; }
        public string? Reason { get; set; }
    }
    internal sealed class WorkflowRecord
    {
        public WorkflowRecord(string kind, string key, string payload, bool update = false)
        { Kind = kind; Key = key; Payload = payload; Update = update; }
        public string Kind { get; }
        public string Key { get; }
        public string Payload { get; }
        public bool Update { get; }
    }
}


