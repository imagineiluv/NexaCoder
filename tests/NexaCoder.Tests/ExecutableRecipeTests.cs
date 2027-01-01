using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Build;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class ExecutableRecipeTests
    {
        const string Recipe = "checks.json";
        static string Sha(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }

        static string Spec(params string[] steps) => "{\"version\":1,\"steps\":[" + string.Join(",", steps) + "]}";

        static async Task<GoalCheckResult> Run(TempRepo repo, ToolContext? context = null, string? expectedSha = null)
        {
            var check = GoalChecks.Parse("recipe " + Recipe + " sha256 " + (expectedSha ?? Sha(repo.Path_(Recipe))));
            return await check.RunAsync(context ?? repo.Context(), new ToolRegistry(), NullAgentObserver.Instance, CancellationToken.None);
        }

        [Fact]
        public async Task Exact_csv_quoted_cells_and_json_value_and_file_hash_are_checked_with_structured_receipts()
        {
            using var repo = new TempRepo();
            repo.Write("output.csv", "Id,Direction,Note\r\n1,UNKNOWN,\"a,b\"\r\n2,EQP_TO_TC,\"a\r\nb\"\r\n");
            repo.Write("output.json", "{\"count\":2,\"direction\":\"UNKNOWN\"}");
            var csv = "{\"id\":\"csv\",\"kind\":\"csv\",\"path\":\"output.csv\",\"header\":[\"Id\",\"Direction\",\"Note\"],\"rowCount\":2,\"rows\":[{\"row\":1,\"values\":[\"1\",\"UNKNOWN\",\"a,b\"]},{\"row\":2,\"values\":[\"2\",\"EQP_TO_TC\",\"a\\r\\nb\"]}],\"unknownCells\":[{\"row\":1,\"column\":2}]}";
            var json = "{\"id\":\"json\",\"kind\":\"json\",\"path\":\"output.json\",\"expected\":{\"direction\":\"UNKNOWN\",\"count\":2}}";
            var hash = "{\"id\":\"identity\",\"kind\":\"sha256\",\"path\":\"output.csv\",\"expectedSha256\":\"" + Sha(repo.Path_("output.csv")) + "\"}";
            repo.Write(Recipe, Spec(csv, json, hash));
            var result = await Run(repo);
            Assert.True(result.Passed, result.Report);
            Assert.False(result.CannotRun);
            using var doc = JsonDocument.Parse(result.Report);
            var root = doc.RootElement;
            Assert.Equal(Sha(repo.Path_(Recipe)), root.GetProperty("recipeSha256").GetString());
            var steps = root.GetProperty("steps");
            Assert.Equal(3, steps.GetArrayLength());
            Assert.Equal(Sha(repo.Path_("output.csv")), steps[0].GetProperty("sha256").GetString());
            Assert.True(steps[0].GetProperty("exactArtifact").GetBoolean());
            Assert.True(steps[1].GetProperty("exactArtifact").GetBoolean());
            Assert.True(steps[2].GetProperty("exactArtifact").GetBoolean());
            Assert.Equal(2, steps[0].GetProperty("rowCount").GetInt32());
            Assert.Equal("passed", steps[0].GetProperty("status").GetString());
        }

        [Theory]
        [InlineData("Id,Direction\n1,EQP_TO_TC\n")]
        [InlineData("Id,Direction\n1,UNKNOWN\n2,UNKNOWN\n")]
        [InlineData("Id,Wrong\n1,UNKNOWN\n")]
        [InlineData("Id,Direction\n1,\"UNKNOWN\"extra\n")]
        [InlineData("Id,Direction\n1,\"UNKNOWN\n")]
        [InlineData("Id,Id\n1,UNKNOWN\n")]
        public async Task Incorrect_or_malformed_csv_is_never_verified(string data)
        {
            using var repo = new TempRepo();
            repo.Write("out.csv", data);
            repo.Write(Recipe, Spec("{\"id\":\"csv\",\"kind\":\"csv\",\"path\":\"out.csv\",\"header\":[\"Id\",\"Direction\"],\"rowCount\":1,\"rows\":[{\"row\":1,\"values\":[\"1\",\"UNKNOWN\"]}],\"unknownCells\":[{\"row\":1,\"column\":2}]}"));
            var result = await Run(repo);
            Assert.False(result.Passed);
            using var doc = JsonDocument.Parse(result.Report);
            Assert.Equal("failed", doc.RootElement.GetProperty("steps")[0].GetProperty("status").GetString());
        }

        [Theory]
        [InlineData("stop", "skipped")]
        [InlineData("continue", "passed")]
        public async Task Failure_policy_controls_next_step_but_never_ignores_failure(string policy, string next)
        {
            using var repo = new TempRepo();
            repo.Write("out.json", "{\"x\":true}");
            repo.Write(Recipe, Spec(
                "{\"id\":\"bad\",\"kind\":\"json\",\"path\":\"out.json\",\"expected\":{\"x\":false},\"onFailure\":\"" + policy + "\"}",
                "{\"id\":\"good\",\"kind\":\"json\",\"path\":\"out.json\",\"expected\":{\"x\":true}}"));
            var result = await Run(repo);
            Assert.False(result.Passed);
            using var doc = JsonDocument.Parse(result.Report);
            Assert.Equal("failed", doc.RootElement.GetProperty("steps")[0].GetProperty("status").GetString());
            Assert.Equal(next, doc.RootElement.GetProperty("steps")[1].GetProperty("status").GetString());
        }

        [Theory]
        [InlineData("{\"id\":\"danger\",\"kind\":\"run\",\"command\":\"whoami\"}")]
        [InlineData("{\"id\":\"device\",\"kind\":\"json\",\"path\":\"CON.json\",\"expected\":{}}")]
        [InlineData("{\"id\":\"drive\",\"kind\":\"json\",\"path\":\"C:/outside.json\",\"expected\":{}}")]
        [InlineData("{\"id\":\"stream\",\"kind\":\"json\",\"path\":\"out.json:secret\",\"expected\":{}}")]
        [InlineData("{\"id\":\"bad\",\"kind\":\"json\",\"path\":\"../secret.json\",\"expected\":{}}")]
        [InlineData("{\"id\":\"bad\",\"kind\":\"json\",\"path\":\"out.json\",\"expected\":{},\"retry\":99}")]
        [InlineData("{\"id\":\"bad\",\"kind\":\"json\",\"path\":\"out.json\",\"expected\":{},\"hidden\":true}")]
        [InlineData("{\"id\":\"first\",\"kind\":\"json\",\"path\":\"out.json\",\"expected\":{}}")]
        public async Task Whole_recipe_is_preflighted_before_any_artifact_is_read(string invalidStep)
        {
            using var repo = new TempRepo();
            repo.Write("out.json", "{}");
            repo.Write(Recipe, Spec("{\"id\":\"first\",\"kind\":\"json\",\"path\":\"out.json\",\"expected\":{}}", invalidStep));
            var result = await Run(repo);
            Assert.False(result.Passed);
            Assert.True(result.CannotRun);
            using var doc = JsonDocument.Parse(result.Report);
            Assert.Equal(0, doc.RootElement.GetProperty("steps").GetArrayLength());
        }

        [Fact]
        public async Task Protected_artifact_and_wrong_recipe_identity_fail_closed_without_file_content()
        {
            using var repo = new TempRepo();
            repo.Write("private/secret.json", "{\"secret\":\"NOT_FOR_MODEL\"}");
            repo.Write(Recipe, Spec("{\"id\":\"read\",\"kind\":\"json\",\"path\":\"private/secret.json\",\"expected\":{}}"));
            var context = repo.Context(rules: new[] { new PermissionRule("read", "private/**", PermissionEffect.Deny) });
            var result = await Run(repo, context);
            Assert.False(result.Passed);
            Assert.True(result.CannotRun);
            Assert.DoesNotContain("NOT_FOR_MODEL", result.Report);
            Assert.DoesNotContain(Sha(repo.Path_("private/secret.json")), result.Report);
            var oldHash = Sha(repo.Path_(Recipe));
            repo.Write(Recipe, Spec("{\"id\":\"different\",\"kind\":\"json\",\"path\":\"private/secret.json\",\"expected\":{}}"));
            var changed = await Run(repo, context, oldHash);
            Assert.False(changed.Passed);
            Assert.True(changed.CannotRun);
            Assert.Contains("digest", changed.Report);
            using var doc = JsonDocument.Parse(changed.Report);
            Assert.Equal(0, doc.RootElement.GetProperty("steps").GetArrayLength());
        }

        [Fact]
        public async Task Partial_json_checks_report_only_partial_coverage_and_reject_duplicate_properties()
        {
            using var repo = new TempRepo();
            repo.Write("out.json", "{\"nested\":{\"a/b\":\"UNKNOWN\"},\"other\":1}");
            repo.Write(Recipe, Spec("{\"id\":\"shape\",\"kind\":\"json\",\"path\":\"out.json\",\"keys\":[\"nested\",\"other\"],\"values\":{\"/nested/a~1b\":\"UNKNOWN\"}}"));
            var pass = await Run(repo);
            Assert.True(pass.Passed, pass.Report);
            using var doc = JsonDocument.Parse(pass.Report);
            Assert.False(doc.RootElement.GetProperty("steps")[0].GetProperty("exactArtifact").GetBoolean());
            repo.Write("out.json", "{\"nested\":{\"a/b\":\"UNKNOWN\",\"a/b\":\"TAMPER\"},\"other\":1}");
            Assert.False((await Run(repo)).Passed);
        }

        [Fact]
        public async Task Current_full_suite_receipt_is_required_not_a_scoped_or_stale_report()
        {
            using var repo = new TempRepo();
            repo.Write("source.cs", "class C {}");
            repo.Write(Recipe, Spec("{\"id\":\"tests\",\"kind\":\"test_receipt\"}"));
            var context = repo.Context();
            Assert.False((await Run(repo, context)).Passed);
            void Record(string? filter) => context.Verification.Record(new CheckJob
            {
                IsTest = true, IsDefaultTarget = true, Filter = filter, Tool = "dotnet", WorkingDirectory = context.Root,
            }, new CheckReport(CheckOutcome.Passed, "Passed")
            {
                Tests = new TestRunSummary { Total = 2, Passed = 2 }, InputFingerprint = VerificationInputs.Capture(context.Root),
            }, context.Backups.Version);
            Record("single");
            Assert.False((await Run(repo, context)).Passed);
            Record(null);
            Assert.True((await Run(repo, context)).Passed);
            repo.Write("source.cs", "class D {}");
            Assert.False((await Run(repo, context)).Passed);
        }

        [Fact]
        public async Task Native_build_and_test_receipts_can_both_be_checked_but_custom_command_cannot_substitute()
        {
            using var repo = new TempRepo();
            repo.Write("source.cs", "class C {}");
            repo.Write(Recipe, Spec("{\"id\":\"build\",\"kind\":\"build_receipt\"}",
                "{\"id\":\"test\",\"kind\":\"test_receipt\"}"));
            var context = repo.Context();
            void Record(bool test, string tool) => context.Verification.Record(new CheckJob
            {
                IsTest = test, IsDefaultTarget = true, Tool = tool, WorkingDirectory = context.Root,
            }, new CheckReport(CheckOutcome.Passed, "Passed")
            {
                Tests = test ? new TestRunSummary { Total = 2, Passed = 2 } : null,
                InputFingerprint = VerificationInputs.Capture(context.Root),
            }, context.Backups.Version);
            Record(false, "custom");
            Record(true, "dotnet");
            Assert.False((await Run(repo, context)).Passed);
            Record(false, "msbuild");
            Assert.True((await Run(repo, context)).Passed);
            Record(true, "custom");
            Assert.False((await Run(repo, context)).Passed);
        }

        [Fact]
        public async Task Sharing_violation_retries_are_bounded_and_missing_file_does_not_retry()
        {
            using var repo = new TempRepo();
            string file = repo.Write("out.json", "{}");
            repo.Write(Recipe, Spec("{\"id\":\"retry\",\"kind\":\"json\",\"path\":\"out.json\",\"expected\":{},\"retry\":2}"));
            using (var locked = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var result = await Run(repo);
                Assert.False(result.Passed);
                using var doc = JsonDocument.Parse(result.Report);
                Assert.Equal(3, doc.RootElement.GetProperty("steps")[0].GetProperty("attempts").GetInt32());
            }
            File.Delete(file);
            var missing = await Run(repo);
            Assert.False(missing.Passed);
            using var report = JsonDocument.Parse(missing.Report);
            Assert.Equal(1, report.RootElement.GetProperty("steps")[0].GetProperty("attempts").GetInt32());
        }

        [Fact]
        public void Goal_requires_a_pinned_recipe_and_cli_selects_recipe_command()
        {
            Assert.Throws<ArgumentException>(() => GoalChecks.Parse("recipe checks.json"));
            var parsed = NexaCoder.Cli.CliOptions.Parse(new[] { "recipe", "check", "checks.json" });
            Assert.Equal("recipe", parsed.Command);
            Assert.Equal(new[] { "check", "checks.json" }, parsed.Arguments);
        }
    }
}
