using System;
using System.Collections.Generic;
namespace NexaSwarmer.Core
{
    public enum Stage { Plan, Develop, Test, Review, AwaitingApproval, Approved, Failed, Interrupted, Cancelled, QaPlan }
    public sealed class StageResult
    {
        public bool Success { get; set; }
        public string? CandidateSha { get; set; }
        public string Detail { get; set; } = "";
        public int? ExitCode { get; set; }
        public string? RoleModel { get; set; }
        public int? Steps { get; set; }
        public long? PromptTokens { get; set; }
        public long? CompletionTokens { get; set; }
        public long? ElapsedMilliseconds { get; set; }
        public List<string> TestIdentities { get; set; } = new List<string>();
        public List<string> FailureDetails { get; set; } = new List<string>();
        public int Tests { get; set; }
        public int FailedTests { get; set; }
        public int SkippedTests { get; set; }
        public string? EvidencePath { get; set; }
        public string? EvidenceSha256 { get; set; }
    }
    public sealed class StageEvent
    {
        public Stage Stage { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RunOutcome? Outcome { get; set; }
        public string? ExecutionId { get; set; }
        public DateTimeOffset AtUtc { get; set; }
        public StageResult Result { get; set; } = new StageResult();
    }
    public sealed class Job
    {
        public int SchemaVersion { get; set; } = 1;
        public string? WorkflowOccurrenceId { get; set; }
        public string? WorkflowNodeId { get; set; }
        public string? RequiredBaseSha { get; set; }
        public List<string> RequiredAncestorShas { get; set; } = new List<string>();
        public string Id { get; set; } = "";
        public string ProjectId { get; set; } = "";
        public string Goal { get; set; } = "";
        public string? ProfileRevision { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RunProvenance? Provenance { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<Stage,string>? ConfiguredModels { get; set; }
        public bool RequiresQaPlan { get; set; }
        public Stage Stage { get; set; }
        public Stage? InterruptedStage { get; set; }
        public string? Lease { get; set; }
        public string? CandidateSha { get; set; }
        public string? VerifiedSha { get; set; }
        public int Attempts { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
        public List<StageEvent> History { get; set; } = new List<StageEvent>();
    }
    public sealed class CreateJobRequest
    {
        public RunProvenance? Provenance { get; set; }
        public string ProjectId { get; set; } = "";
        public string Goal { get; set; } = "";
    }
    public sealed class RetireJobRequest
    {
        public bool Acknowledged { get; set; }
    }
    public sealed class ApproveJobRequest
    {
        public string CandidateSha { get; set; } = "";
    }
}

