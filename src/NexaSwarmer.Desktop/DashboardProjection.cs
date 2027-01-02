using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NexaSwarmer.Core;

namespace NexaSwarmer.Desktop
{
    // Pure UI projection: never infer an active run merely from its planned stage.
    public static class DashboardProjection
    {
        public sealed class Metric
        {
            public string Text { get; }
            public Metric(string text) { Text = text; }
        }
        public static PrepareReleaseRequest? ReleaseRequest(Job? job)
        {
            if (job == null || job.Stage != Stage.Approved || job.Lease != null || !JobStore.IsCommit(job.CandidateSha) || job.CandidateSha != job.VerifiedSha) return null;
            var baseline = job.History.FirstOrDefault(h => h.Stage == Stage.Plan && h.Result.Success)?.Result.CandidateSha;
            return JobStore.IsCommit(baseline) && baseline != job.CandidateSha ? new PrepareReleaseRequest { CandidateSha = job.CandidateSha!, TargetSha = baseline! } : null;
        }
        public static string State(Job job)
        {
            if (job.Stage == Stage.Cancelled && job.Lease != null) return "Cancelling";
            if (job.Stage == Stage.AwaitingApproval) return "Approval";
            if (job.Stage == Stage.Interrupted) return "Interrupted";
            if (job.Stage == Stage.Approved) return "Approved";
            if (job.Stage == Stage.Cancelled) return "Cancelled";
            if (job.Stage == Stage.Failed) return "Failed";
            return job.Lease != null ? "Running" : "Queued";
        }
        public static string StepState(Job? job, Stage step)
        {
            if (job == null) return "Waiting";
            var last = job.History.LastOrDefault(h => h.Stage == step);
            if (job.Stage == Stage.Interrupted && job.InterruptedStage == step) return "Interrupted";
            // Cancellation is a job-level state. No exact active stage is exposed after cancellation.
            if (job.Stage == step)
            {
                if (step == Stage.AwaitingApproval) return "Approval";
                bool repair = step == Stage.Develop && (job.Attempts > 1 || job.History.Any(h => (h.Stage == Stage.Test || h.Stage == Stage.Review) && !h.Result.Success));
                return repair ? (job.Lease != null ? "Repair running" : "Repair queued") : State(job);
            }
            if (job.Stage == Stage.Approved && step == Stage.AwaitingApproval) return "Complete";
            if ((step == Stage.Test || step == Stage.Review) && last?.Result.Success == true &&
                (job.VerifiedSha == null || !string.Equals(last.Result.CandidateSha, job.VerifiedSha, StringComparison.Ordinal))) return "Recheck";
            if (last != null) return HistoricalState(last);
            return "Waiting";
        }
        public static string HistoricalState(StageEvent receipt)
        {
            // V3 adds an explicit durable outcome; older binary/history can have no such property.
            string? outcome = typeof(StageEvent).GetProperty("Outcome")?.GetValue(receipt)?.ToString();
            if (string.Equals(outcome,"Interrupted",StringComparison.OrdinalIgnoreCase)) return "Interrupted";
            if (string.Equals(outcome,"Cancelled",StringComparison.OrdinalIgnoreCase)) return "Cancelled";
            if (string.Equals(outcome,"Unmeasured",StringComparison.OrdinalIgnoreCase)) return "Unmeasured";
            return receipt.Result.Success ? "Complete" : "Attention";
        }
        public static string PageQuery(int offset,string? query,string? status)
        {
            if(offset<0)throw new ArgumentOutOfRangeException(nameof(offset));
            string route="jobs/page?offset="+offset.ToString(CultureInfo.InvariantCulture)+"&limit=50&compact=true";
            if(!string.IsNullOrWhiteSpace(status) && !string.Equals(status,"All",StringComparison.OrdinalIgnoreCase))route+="&status="+Uri.EscapeDataString(status!.ToLowerInvariant());
            if(!string.IsNullOrWhiteSpace(query))route+="&boardSearch="+Uri.EscapeDataString(query!);
            return route;
        }
        public static bool CanApprove(Job? job,bool current) => current && job?.Stage==Stage.AwaitingApproval && job.Lease==null && JobStore.IsCommit(job.CandidateSha) && job.CandidateSha==job.VerifiedSha;
        public static string NextAction(Job? job,bool current)
        {
            if(job==null)return "Select a job to inspect its current gate.";
            if(!current)return "Job detail is stale or loading. Refresh before taking action.";
            if(job.Stage==Stage.Cancelled && job.Lease!=null)return "Cancellation requested. Wait for verified worker termination.";
            if(job.Stage==Stage.AwaitingApproval)return CanApprove(job,true)?"Review evidence and exact candidate before approving. Approval does not merge.":"Approval evidence is incomplete; refresh and reconcile the exact candidate.";
            if(job.Stage==Stage.Approved)return "Approved, not integrated by this action. Prepare release evidence; integration is separate.";
            if(job.Stage==Stage.Interrupted)return "Inspect uncertain worker and worktree; retire only after reconciliation.";
            if(job.Stage==Stage.Failed)return "Stopped with a recorded failure. Inspect the latest issue before creating a new job.";
            if(job.Stage==Stage.Cancelled)return "Cancelled. No further action is queued.";
            if(job.Lease==null)return "Queued for "+job.Stage+". Waiting for a worker.";
            return "Worker active: "+job.Stage+". Await stage evidence; no completion claim yet.";
        }
        public static string QaSummary(Job? job)
        {
            if(job==null)return "QA not measured";
            var last=job.History.LastOrDefault(h=>h.Stage==Stage.Test);
            if(last==null)return "QA not measured";
            if(!last.Result.Success)return "Last QA not passed";
            if(job.CandidateSha==null || job.VerifiedSha!=job.CandidateSha || last.Result.CandidateSha!=job.CandidateSha)return "QA recheck required";
            return "QA evidence: "+last.Result.Tests.ToString(CultureInfo.InvariantCulture)+" tests, "+last.Result.FailedTests.ToString(CultureInfo.InvariantCulture)+" failed, "+last.Result.SkippedTests.ToString(CultureInfo.InvariantCulture)+" skipped";
        }
        public static bool Matches(Job job, string? query, string? filter)
        {
            if (!string.IsNullOrEmpty(filter) && filter != "All" && State(job) != filter) return false;
            if (string.IsNullOrWhiteSpace(query)) return true;
            var fields = new[] { job.Id, job.ProjectId, job.Goal, job.CandidateSha, job.VerifiedSha, State(job), job.Stage.ToString() };
            return query!.Split(new[] {' ', '\t', '\r', '\n'}, StringSplitOptions.RemoveEmptyEntries)
                .All(term => fields.Any(f => f != null && f.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0));
        }
        public static string Revision(IEnumerable<Job> rows, string? query, string? filter)
        {
            return string.Join("|", rows.Select(j => j.Id + ":" + j.UpdatedUtc.ToString("o", CultureInfo.InvariantCulture) + ":" + j.Stage + ":" + j.Lease))
                + "\n" + query + "\n" + filter;
        }
        public static Metric Tokens(Job? job)
        {
            if (job == null) return new Metric("Not reported");
            var relevant = job.History.Select(h => h.Result)
                .Where(r => r.RoleModel != null || r.PromptTokens.HasValue || r.CompletionTokens.HasValue).ToArray();
            int reported = 0;
            decimal count = 0;
            bool incomplete = false;
            foreach (var r in relevant)
            {
                if (r.PromptTokens >= 0) { count += r.PromptTokens.Value; reported++; }
                if (r.CompletionTokens >= 0) { count += r.CompletionTokens.Value; reported++; }
                incomplete |= !(r.PromptTokens >= 0 && r.CompletionTokens >= 0);
            }
            return new Metric(reported == 0 ? "Not reported" : count.ToString("N0", CultureInfo.InvariantCulture) + (incomplete ? "+" : ""));
        }
        public static Metric Elapsed(Job? job)
        {
            if (job == null) return new Metric("Not reported");
            var history = job.History.ToArray();
            var valid = history.Where(h => h.Result.ElapsedMilliseconds >= 0).ToArray();
            if (valid.Length == 0) return new Metric("Not reported");
            var seconds = valid.Sum(h => (decimal)h.Result.ElapsedMilliseconds!.Value / 1000);
            return new Metric(seconds.ToString("N1", CultureInfo.InvariantCulture) + " s" + (valid.Length != history.Length ? "+" : ""));
        }
    }
}