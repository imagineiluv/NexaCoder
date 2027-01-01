using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Permissions;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class TableTransformRecipeTests
    {
        const string Source = "name\tvalue\tdirection\r\n\"foo,bar\"\t\"line1\r\nline2\"\t\r\n\"a\"\"b\"\t\"X\tY\"\tHCM -> TC\r\n";
        const string Manifest = "{\"version\":1,\"kind\":\"tsv_to_csv\",\"source\":\"source.tsv\",\"output\":\"workflow.csv\",\"expectedColumns\":3,\"rows\":[2,3],\"columns\":[{\"name\":\"row\",\"rowNumber\":true},{\"name\":\"name\",\"column\":1},{\"name\":\"value\",\"column\":2},{\"name\":\"direction\",\"column\":3,\"empty\":\"UNKNOWN\"}]}";
        const string Expected = "row,name,value,direction\r\n2,\"foo,bar\",\"line1\r\nline2\",UNKNOWN\r\n3,\"a\"\"b\",\"X\tY\",HCM -> TC\r\n";

        static void Setup(TempRepo repo, string manifest = Manifest)
        {
            repo.Write("source.tsv", Source);
            repo.Write("recipe.json", manifest);
        }

        [Fact]
        public async Task Preview_and_run_preserve_the_exact_selected_cells_and_hash_and_journal()
        {
            using var repo = new TempRepo();
            Setup(repo);
            var context = repo.Context();
            var preview = await TableTransformRecipe.RunAsync("recipe.json", context, true, CancellationToken.None);
            Assert.True(preview.Passed, preview.Report);
            Assert.False(File.Exists(repo.Path_("workflow.csv")));
            Assert.Empty(context.Backups.Changes);
            var run = await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None, new TestReceipt());
            Assert.True(run.Passed, run.Report);
            Assert.Equal(Expected, repo.Read("workflow.csv"));
            Assert.Equal(Source, repo.Read("source.tsv"));
            Assert.Equal(preview.OutputSha256, run.OutputSha256);
            Assert.Equal(2, run.Rows);
            Assert.Equal(4, run.Columns);
            Assert.Single(context.Backups.Changes);
        }

        [Fact]
        public async Task Existing_output_is_never_overwritten_even_when_read_before()
        {
            using var repo = new TempRepo();
            Setup(repo);
            repo.Write("workflow.csv", "external");
            var context = repo.Context();
            Assert.False((await new ReadTool().Run(context, new { path = "workflow.csv" })).IsError);
            var run = await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None, new TestReceipt());
            Assert.False(run.Passed);
            Assert.Contains("exists", run.Report);
            Assert.Equal("external", repo.Read("workflow.csv"));
            Assert.Empty(context.Backups.Changes);
        }

        [Theory]
        [InlineData("\"tsv_to_csv\"", "\"shell\"", "kind")]
        [InlineData("\"expectedColumns\":3", "\"expectedColumns\":4", "column count")]
        [InlineData("[2,3]", "[2,2]", "duplicate row")]
        [InlineData("[2,3]", "[2,999]", "row")]
        [InlineData("\"column\":3", "\"column\":99", "column")]
        [InlineData("\"UNKNOWN\"", "\"invented direction\"", "UNKNOWN")]
        [InlineData("\"workflow.csv\"", "\"../outside.csv\"", "path")]
        [InlineData("\"version\":1", "\"version\":1,\"command\":\"echo unsafe\"", "unexpected")]
        [InlineData("\"version\":1", "\"version\":1,\"version\":1", "duplicate")]
        public async Task Invalid_manifest_does_not_create_an_artifact(string from, string to, string expected)
        {
            using var repo = new TempRepo();
            Setup(repo, Manifest.Replace(from, to));
            var context = repo.Context();
            var result = await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None, new TestReceipt());
            Assert.False(result.Passed);
            Assert.Contains(expected, result.Report);
            Assert.False(File.Exists(repo.Path_("workflow.csv")));
            Assert.Empty(context.Backups.Changes);
        }

        sealed class ChangingApproval : IApprovalPrompt
        {
            readonly Action _action;
            public ChangingApproval(Action action) => _action = action;
            public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken ct)
            {
                if (request.Action == "edit") _action();
                return Task.FromResult(new ApprovalDecision(ApprovalAnswer.Yes));
            }
        }

        [Theory]
        [InlineData("source.tsv")]
        [InlineData("recipe.json")]
        [InlineData("workflow.csv")]
        public async Task Mutation_during_approval_is_not_silently_accepted(string changed)
        {
            using var repo = new TempRepo();
            Setup(repo);
            var context = repo.Context(autoApprove: false, prompt: new ChangingApproval(() => repo.Write(changed, "external")));
            var result = await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None, new TestReceipt());
            Assert.False(result.Passed);
            Assert.Contains("changed", result.Report);
            Assert.Empty(context.Backups.Changes);
            if (changed == "workflow.csv") Assert.Equal("external", repo.Read(changed));
            else Assert.False(File.Exists(repo.Path_("workflow.csv")));
        }

        [Fact]
        public async Task Denied_read_cannot_create_output()
        {
            using var repo = new TempRepo();
            Setup(repo);
            var context = repo.Context(autoApprove: false, prompt: new FixedApproval(ApprovalAnswer.No));
            Assert.False((await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None, new TestReceipt())).Passed);
            Assert.False(File.Exists(repo.Path_("workflow.csv")));
        }
        sealed class TestReceipt : ITableTransformReceipt
        {
            public void BeforeCommit(TableTransformIntent intent) { }
            public void AfterCommit(TableTransformResult result) { }
        }

        sealed class FailingReceipt : ITableTransformReceipt
        {
            readonly bool _before;
            readonly ITableTransformReceipt _inner;
            public FailingReceipt(bool before, ITableTransformReceipt inner) { _before = before; _inner = inner; }
            public void BeforeCommit(TableTransformIntent intent)
            {
                if (_before) throw new IOException("injected pre-commit storage failure");
                _inner.BeforeCommit(intent);
            }
            public void AfterCommit(TableTransformResult result) { throw new IOException("injected post-commit storage failure"); }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Durable_receipt_failure_is_never_reported_as_completed_or_replayed(bool before)
        {
            using var repo = new TempRepo();
            Setup(repo);
            var context = repo.Context();
            var receipt = new SessionTableTransformReceipt(context);
            var result = await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None, new FailingReceipt(before, receipt));
            Assert.False(result.Passed);
            if (before)
            {
                Assert.False(File.Exists(repo.Path_("workflow.csv")));
                Assert.Contains("before", result.Report);
                Assert.Empty(context.Backups.Changes);
            }
            else
            {
                Assert.Equal(Expected, repo.Read("workflow.csv"));
                Assert.Contains("review", result.Report);
                var reopened = NexaCoder.Core.Agent.SessionStore.ForRepository(repo.Root).Load(receipt.SessionId);
                Assert.True(reopened.UncertainToolCalls > 0);
                Assert.Equal(NexaCoder.Core.Tools.AgentMode.Plan, reopened.Session.Mode);
                Assert.False((await TableTransformRecipe.RunAsync("recipe.json", repo.Context(), false, CancellationToken.None, new TestReceipt())).Passed);
                Assert.Equal(Expected, repo.Read("workflow.csv"));
            }
        }

        [Fact]
        public async Task Native_receipt_survives_reload_with_verified_undo_and_no_uncertain_call()
        {
            using var repo = new TempRepo();
            Setup(repo);
            var context = repo.Context();
            var receipt = new SessionTableTransformReceipt(context);
            var result = await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None, receipt);
            Assert.True(result.Passed, result.Report);
            var reopened = NexaCoder.Core.Agent.SessionStore.ForRepository(repo.Root).Load(receipt.SessionId);
            Assert.Equal(0, reopened.UncertainToolCalls);
            Assert.Single(reopened.Undo);
            Assert.Equal(result.OutputSha256, reopened.Undo[0].AfterHash);
            Assert.Equal(Expected, repo.Read("workflow.csv"));
        }

        sealed class CompetingOutputReceipt : ITableTransformReceipt
        {
            readonly string _output;
            readonly ITableTransformReceipt _inner;
            public CompetingOutputReceipt(string output, ITableTransformReceipt inner) { _output = output; _inner = inner; }
            public void BeforeCommit(TableTransformIntent intent) => _inner.BeforeCommit(intent);
            public void AfterCommit(TableTransformResult result)
            {
                File.WriteAllText(_output, "external");
                _inner.AfterCommit(result);
            }
        }

        [Fact]
        public async Task Competing_output_mutation_cannot_be_recorded_as_verified_success()
        {
            using var repo = new TempRepo();
            Setup(repo);
            var context = repo.Context();
            var receipt = new SessionTableTransformReceipt(context);
            var result = await TableTransformRecipe.RunAsync("recipe.json", context, false, CancellationToken.None,
                new CompetingOutputReceipt(repo.Path_("workflow.csv"), receipt));
            Assert.False(result.Passed);
            Assert.Contains("review", result.Report);
            var reopened = NexaCoder.Core.Agent.SessionStore.ForRepository(repo.Root).Load(receipt.SessionId);
            Assert.True(reopened.UncertainToolCalls > 0);
            Assert.Equal(Expected, repo.Read("workflow.csv"));
        }

        [Theory]
        [InlineData("=1+1")]
        [InlineData("  +SUM(1,2)")]
        [InlineData("@SUM(1,2)")]
        [InlineData("-SUM(1,2)")]
        public async Task Formula_like_values_are_rejected_without_mutating_exact_cells(string value)
        {
            using var repo = new TempRepo();
            Setup(repo);
            repo.Write("source.tsv", "name\tvalue\tdirection\r\n" + value + "\t1\t\r\nknown\t2\tHCM -> TC\r\n");
            var result = await TableTransformRecipe.RunAsync("recipe.json", repo.Context(), false, CancellationToken.None, new TestReceipt());
            Assert.False(result.Passed);
            Assert.Contains("formula", result.Report);
            Assert.False(File.Exists(repo.Path_("workflow.csv")));
        }

        [Fact]
        public async Task Negative_numeric_value_is_preserved()
        {
            using var repo = new TempRepo();
            Setup(repo);
            repo.Write("source.tsv", "name\tvalue\tdirection\r\nknown\t-2.50\t\r\nknown\t2\tHCM -> TC\r\n");
            var result = await TableTransformRecipe.RunAsync("recipe.json", repo.Context(), false, CancellationToken.None, new TestReceipt());
            Assert.True(result.Passed, result.Report);
            Assert.Contains("known,-2.50,UNKNOWN", repo.Read("workflow.csv"));
        }

        [Fact]
        public async Task Internal_state_directory_is_not_a_recipe_output_target()
        {
            using var repo = new TempRepo();
            Setup(repo, Manifest.Replace("workflow.csv", ".nexacoder/workflow.csv"));
            Directory.CreateDirectory(repo.Path_(".nexacoder"));
            var result = await TableTransformRecipe.RunAsync("recipe.json", repo.Context(), false, CancellationToken.None, new TestReceipt());
            Assert.False(result.Passed);
            Assert.False(File.Exists(repo.Path_(".nexacoder/workflow.csv")));
        }

        [Fact]
        public async Task No_durable_receipt_means_no_write()
        {
            using var repo = new TempRepo();
            Setup(repo);
            var result = await TableTransformRecipe.RunAsync("recipe.json", repo.Context(), false, CancellationToken.None);
            Assert.False(result.Passed);
            Assert.Contains("receipt", result.Report);
            Assert.False(File.Exists(repo.Path_("workflow.csv")));
        }
    }
}
