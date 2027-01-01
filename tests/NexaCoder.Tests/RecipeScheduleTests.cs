using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Permissions;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class RecipeScheduleTests
    {
        static readonly DateTimeOffset Now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        const string State = ".nexacoder/scheduled-checks";
        const string Schedule = "schedule.json";
        static string Sha(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }
        static string Check(TempRepo repo)
        {
            repo.Write("actual.json", "{\"count\":1}");
            repo.Write("check.json", "{\"version\":1,\"steps\":[{\"id\":\"count\",\"kind\":\"json\",\"path\":\"actual.json\",\"expected\":{\"count\":1}}]}");
            return Sha(repo.Path_("check.json"));
        }
        static string Job(string id, string hash, string trigger = "\"dueUtc\":\"2027-01-01T12:00:00Z\"", string path = "check.json")
            => "{\"id\":" + JsonSerializer.Serialize(id) + ",\"recipe\":" + JsonSerializer.Serialize(path) +
                ",\"sha256\":\"" + hash + "\"," + trigger + "}";
        static void Write(TempRepo repo, params string[] jobs)
            => repo.Write(Schedule, "{\"version\":1,\"jobs\":[" + string.Join(",", jobs) + "]}");
        static Task<ScheduleRunResult> Run(TempRepo repo, DateTimeOffset? now = null, string? eventName = null,
            CancellationToken cancel = default, ToolContext? context = null)
            => RecipeSchedule.RunAsync(Schedule, context ?? repo.Context(), eventName, cancel, () => now ?? Now);

        [Fact]
        public async Task Run_due_rejects_invalid_manifest_before_creating_state()
        {
            using var repo = new TempRepo();
            Write(repo);
            var options = CliOptions.Parse(new[] { "recipe", "run-due", Schedule, "-C", repo.Root });
            Assert.Equal(1, await RecipeCommand.RunAsync(options));
            Assert.False(Directory.Exists(repo.Path_(".nexacoder")));
        }

        [Fact]
        public async Task Exact_utc_due_boundary_and_restart_prevent_duplicate_observation()
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            var future = await Run(repo, Now.AddTicks(-1));
            Assert.Equal("not_due", Assert.Single(future.Jobs).Status);
            Assert.Equal(0, future.FreshPassedCount);
            Assert.False(Directory.Exists(repo.Path_(State)));
            var first = await Run(repo);
            Assert.Equal("passed", Assert.Single(first.Jobs).Status);
            Assert.True(first.Succeeded);
            Assert.Equal(1, first.FreshPassedCount);
            Assert.Equal(1, first.FreshOutcomeCount);
            repo.Write("actual.json", "{\"count\":2}");
            var second = await Run(repo, Now.AddDays(1));
            Assert.Equal("already_passed", Assert.Single(second.Jobs).Status);
            Assert.Null(second.Jobs[0].Evidence);
            Assert.Equal(0, second.FreshPassedCount);
            Assert.Equal(0, second.FreshOutcomeCount);
            Assert.Equal(3, Directory.GetFiles(repo.Path_(State)).Length);
        }

        [Fact]
        public async Task Event_hook_runs_only_explicit_matching_check_and_only_once()
        {
            using var repo = new TempRepo();
            var hash = Check(repo);
            Write(repo, Job("timed", hash), Job("event", hash, "\"event\":\"lot-ready\""));
            Assert.Equal("event_wait", (await Run(repo, eventName: "other")).Jobs[1].Status);
            Assert.False(Directory.Exists(repo.Path_(State)));
            var result = await Run(repo, eventName: "lot-ready");
            Assert.Equal("not_due", result.Jobs[0].Status);
            Assert.Equal("passed", result.Jobs[1].Status);
            Assert.Equal("already_passed", (await Run(repo, eventName: "lot-ready")).Jobs[1].Status);
        }

        [Fact]
        public async Task Concurrent_invocations_are_exclusive_and_never_run_twice()
        {
            using var repo = new TempRepo();
            Write(repo, Job("same", Check(repo)));
            Directory.CreateDirectory(repo.Path_(State));
            using (File.Open(repo.Path_(State + "/scheduler.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                Assert.False((await Run(repo)).Succeeded);
            var pair = await Task.WhenAll(Task.Run(() => Run(repo)), Task.Run(() => Run(repo)));
            Assert.Single(pair.Where(x => x.Jobs.Any(j => j.Status == "passed")));
            Assert.Equal("already_passed", (await Run(repo)).Jobs[0].Status);
        }

        [Fact]
        public async Task Interrupted_or_malformed_receipt_never_replays()
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            repo.Write(State + "/job-sample.pending.json", "{");
            var result = await Run(repo);
            Assert.Equal("unknown", Assert.Single(result.Jobs).Status);
            Assert.False(result.Succeeded);
            Assert.False(File.Exists(repo.Path_(State + "/job-sample.result.json")));
        }

        [Fact]
        public async Task Pinned_recipe_revision_changed_is_blocked_and_cannot_be_reused_under_same_id()
        {
            using var repo = new TempRepo();
            var hash = Check(repo);
            Write(repo, Job("sample", hash));
            repo.Write("check.json", "{\"version\":1,\"steps\":[]}");
            Assert.Equal("blocked", (await Run(repo)).Jobs[0].Status);
            Write(repo, Job("sample", Sha(repo.Path_("check.json"))));
            Assert.Equal("unknown", (await Run(repo)).Jobs[0].Status);
        }

        [Theory]
        [InlineData("\"dueUtc\":\"2027-01-01T12:00:00+00:00\"")]
        [InlineData("\"dueUtc\":\"2027-01-01T12:00:00Z\",\"event\":\"ready\"")]
        [InlineData("\"dueUtc\":\"2027-01-01T12:00:00Z\",\"command\":\"powershell\"")]
        [InlineData("\"dueUtc\":\"2027-01-01T12:00:00Z\",\"dueUtc\":\"2027-01-01T12:00:00Z\"")]
        [InlineData("\"event\":\"../unsafe\"")]
        public async Task Malformed_trigger_rejected_before_any_state(string trigger)
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)), Job("bad", Check(repo), trigger));
            Assert.False((await Run(repo)).Succeeded);
            Assert.False(Directory.Exists(repo.Path_(State)));
        }

        [Theory]
        [InlineData("../outside.json")]
        [InlineData("C:\\outside.json")]
        [InlineData(".nexacoder/session.json")]
        [InlineData("NUL.json")]
        [InlineData("check.json:stream")]
        public async Task Unsafe_path_and_duplicate_jobs_rejected_before_state(string path)
        {
            using var repo = new TempRepo();
            var hash = Check(repo);
            Write(repo, Job("sample", hash), Job("bad", hash, path: path));
            Assert.False((await Run(repo)).Succeeded);
            Assert.False(Directory.Exists(repo.Path_(State)));
            Write(repo, Job("sample", hash), Job("SAMPLE", hash));
            Assert.False((await Run(repo)).Succeeded);
            Assert.False(Directory.Exists(repo.Path_(State)));
        }

        [Fact]
        public async Task Duplicate_receipt_property_is_never_reported_as_previous_success()
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            Assert.True((await Run(repo)).Succeeded);
            var final = State + "/job-sample.result.json";
            var valid = repo.Read(final);
            repo.Write(final, valid.Substring(0, valid.Length - 1) + ",\"status\":\"passed\"}");
            Assert.Equal("unknown", (await Run(repo)).Jobs[0].Status);
        }

        [Fact]
        public async Task Cancel_after_pending_intent_then_restart_does_not_replay()
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            using var cancel = new CancellationTokenSource();
            int calls = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                RecipeSchedule.RunAsync(Schedule, repo.Context(), null, cancel.Token,
                    () => { if (++calls == 2) cancel.Cancel(); return Now; }));
            Assert.True(File.Exists(repo.Path_(State + "/job-sample.pending.json")));
            Assert.Equal("unknown", (await Run(repo)).Jobs[0].Status);
        }

        [Fact]
        public async Task Excessive_jobs_and_oversized_manifest_are_rejected_before_state()
        {
            using var repo = new TempRepo();
            var hash = Check(repo);
            Write(repo, Enumerable.Range(1, 9).Select(i => Job("job" + i, hash)).ToArray());
            Assert.False((await Run(repo)).Succeeded);
            repo.Write(Schedule, new string(' ', 32769));
            Assert.False((await Run(repo)).Succeeded);
            Assert.False(Directory.Exists(repo.Path_(State)));
        }

        [Fact]
        public async Task Read_denials_are_not_overridden_by_receipt_execution()
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            var context = repo.Context(rules: new[] { new PermissionRule("read", Schedule, PermissionEffect.Deny) });
            Assert.False((await Run(repo, context: context)).Succeeded);
            Assert.False(Directory.Exists(repo.Path_(State)));
            context = repo.Context(rules: new[] { new PermissionRule("read", "actual.json", PermissionEffect.Deny) });
            Assert.Equal("blocked", (await Run(repo, context: context)).Jobs[0].Status);
        }

        [Fact]
        public async Task Prior_failure_and_blocked_results_remain_historical_and_not_fresh()
        {
            using var repo = new TempRepo();
            var hash = Check(repo);
            Write(repo, Job("failed", hash));
            repo.Write("actual.json", "{\"count\":2}");
            Assert.Equal("failed", (await Run(repo)).Jobs[0].Status);
            Assert.Equal("already_failed", (await Run(repo)).Jobs[0].Status);
            Write(repo, Job("blocked", hash));
            repo.Write("check.json", "{}");
            Assert.Equal("blocked", (await Run(repo)).Jobs[0].Status);
            Assert.Equal("already_blocked", (await Run(repo)).Jobs[0].Status);
        }

        [Theory]
        [InlineData("timestamp")]
        [InlineData("truncated")]
        [InlineData("emptySteps")]
        [InlineData("wrongStepStatus")]
        [InlineData("badDigest")]
        [InlineData("badAttempts")]
        public async Task Damaged_historical_success_receipts_fail_closed(string damage)
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            Assert.True((await Run(repo)).Succeeded);
            var final = State + "/job-sample.result.json";
            var node = JsonNode.Parse(repo.Read(final))!.AsObject();
            var evidence = node["evidence"]!.AsObject();
            var step = evidence["steps"]![0]!.AsObject();
            switch (damage)
            {
                case "timestamp": node["observedUtc"] = null; break;
                case "truncated": evidence.Remove("steps"); evidence.Remove("error"); break;
                case "emptySteps": evidence["steps"] = new JsonArray(); break;
                case "wrongStepStatus": step["status"] = "failed"; break;
                case "badDigest": step["sha256"] = "wrong"; break;
                case "badAttempts": step["attempts"] = 100; break;
            }
            repo.Write(final, node.ToJsonString());
            var report = await Run(repo);
            Assert.False(report.Succeeded);
            Assert.Equal("unknown", report.Jobs[0].Status);
        }

        [Theory]
        [InlineData("read", ".nexacoder/scheduled-checks/**")]
        [InlineData("edit", ".nexacoder/scheduled-checks/**")]
        [InlineData("edit", ".nexacoder/scheduled-checks/*.tmp")]
        public async Task Explicit_internal_state_deny_is_not_bypassed(string action, string resource)
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            var context = repo.Context(rules: new[] { new PermissionRule(action, resource, PermissionEffect.Deny) });
            Assert.False((await Run(repo, context: context)).Succeeded);
            Assert.False(Directory.Exists(repo.Path_(State)));
        }

        [Fact]
        public async Task Cancellation_before_run_creates_no_pending_receipt()
        {
            using var repo = new TempRepo();
            Write(repo, Job("sample", Check(repo)));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(repo, cancel: cancel.Token));
            Assert.False(Directory.Exists(repo.Path_(State)));
        }
    }
}
