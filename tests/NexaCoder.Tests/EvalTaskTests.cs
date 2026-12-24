using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using NexaCoder.Cli;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>
    /// Keeps evals/tasks consistent and tests the grading that needs no build. Whether a task fails as given and its
    /// solution builds and passes is checked by "nexacoder eval --check-tasks", which runs MSBuild and vstest.
    /// </summary>
    public class EvalTaskTests
    {
        internal static string RepoRoot()
        {
            var dir = AppContext.BaseDirectory;
            while (dir is not null && !File.Exists(Path.Combine(dir, "NexaCoder.sln"))) dir = Path.GetDirectoryName(dir);
            return dir ?? throw new InvalidOperationException("NexaCoder.sln not found above the test output folder.");
        }

        public static IEnumerable<object[]> Tasks() =>
            Directory.GetDirectories(Path.Combine(RepoRoot(), "evals", "tasks")).OrderBy(t => t, StringComparer.Ordinal).Select(t => new object[] { Path.GetFileName(t) });

        [Fact]
        public void Example_config_loads_with_default_values()
        {
            using var empty = new TempRepo();
            var config = NexaCoder.Core.Config.NexaConfig.Load(empty.Root, Path.Combine(RepoRoot(), "nexacoder.example.json"));
            var defaults = new NexaCoder.Core.Config.NexaConfig();
            Assert.Equal(defaults.Llm.BaseUrl, config.Llm.BaseUrl);
            Assert.Equal(defaults.Llm.ContextWindow, config.Llm.ContextWindow);
            Assert.Equal(defaults.Agent.SyntaxCheck, config.Agent.SyntaxCheck);
            Assert.Equal(defaults.Limits.ReadMaxLines, config.Limits.ReadMaxLines);
            Assert.Empty(config.Permissions);
        }

        [Theory]
        [MemberData(nameof(Tasks))]
        public void Task_is_well_formed_and_its_solution_passes_the_checks_that_need_no_build(string name)
        {
            var task = EvalTask.Load(Path.Combine(RepoRoot(), "evals", "tasks", name));
            Assert.False(string.IsNullOrWhiteSpace(task.Prompt));
            Assert.NotEqual("other", task.Category);
            var checks = task.Checks.OfType<JsonObject>().ToList();
            Assert.NotEmpty(checks);
            Assert.All(checks, c => Assert.Contains(c["type"]?.ToString(), EvalGrader.KnownChecks));
            Assert.True(Directory.Exists(task.SolutionDir) || task.ReferenceAnswer is not null, "a task needs solution/ or referenceAnswer");
            if (checks.Any(c => c["type"]!.ToString() == "test")) Assert.True(checks.Any(c => c["type"]!.ToString() == "build"), "test checks come with a build check");
            foreach (var c in checks.Where(c => c["type"]!.ToString() == "testFails"))
            {
                Assert.True(Directory.Exists(Path.Combine(task.Dir, c["mutant"]!.ToString())), $"mutant folder {c["mutant"]} is missing");
            }

            using var work = new TempRepo();
            task.Prepare(work.Root);
            var before = EvalGrader.Snapshot(work.Root);
            if (Directory.Exists(task.SolutionDir)) EvalTask.CopyDirectory(task.SolutionDir, work.Root);
            var changed = EvalGrader.Changes(before, EvalGrader.Snapshot(work.Root));

            Assert.Empty(EvalGrader.Check(task.Checks, work.Root, task.ReferenceAnswer ?? ""));
            foreach (var c in checks.Where(c => c["type"]!.ToString() == "changedFiles")) Assert.Empty(EvalGrader.CheckChangedFiles(c, changed));
        }

        [Fact]
        public void A_task_starts_from_its_base_repository_with_repo_laid_over_it()
        {
            using var evals = new TempRepo();
            evals.Write("repos/demo/a.txt", "base a");
            evals.Write("repos/demo/b.txt", "base b");
            evals.Write("tasks/t1/repo/b.txt", "task b");
            evals.Write("tasks/t1/task.json", "{ // a comment\n \"base\": \"demo\", \"prompt\": \"do it\", \"checks\": [], }");

            var task = Assert.Single(EvalTask.LoadAll(evals.Path_("tasks"), null));
            using var work = new TempRepo();
            task.Prepare(work.Root);

            Assert.Equal("t1", task.Name);
            Assert.Equal("other", task.Category);
            Assert.Equal(EvalTask.DefaultTimeoutMinutes, task.TimeoutMinutes);
            Assert.Equal("base a", work.Read("a.txt"));
            Assert.Equal("task b", work.Read("b.txt"));
            Assert.Empty(EvalTask.LoadAll(evals.Path_("tasks"), "other-name"));
        }

        [Fact]
        public void A_task_with_a_missing_base_is_refused()
        {
            using var evals = new TempRepo();
            evals.Write("tasks/t1/task.json", "{ \"base\": \"nowhere\", \"prompt\": \"do it\", \"checks\": [] }");

            var ex = Assert.Throws<ArgumentException>(() => EvalTask.Load(evals.Path_("tasks/t1")));
            Assert.Contains("base repository not found", ex.Message);
        }

        [Fact]
        public void Changed_files_are_compared_with_the_start_and_skip_build_output()
        {
            using var repo = new TempRepo();
            repo.Write("src/a.cs", "class A { }");
            repo.Write("src/c.cs", "class C { }");
            repo.Write("bin/x.dll", "1");
            var before = EvalGrader.Snapshot(repo.Root);

            repo.Write("src/a.cs", "class A { int X; }");
            repo.Write("src/b.cs", "class B { }");
            File.Delete(repo.Path_("src/c.cs"));
            repo.Write("bin/x.dll", "2");
            repo.Write("obj/y.cache", "2");
            repo.Write("TestResults/run.trx", "<x/>");

            Assert.Equal(new[] { "src/a.cs", "src/b.cs", "src/c.cs" }, EvalGrader.Changes(before, EvalGrader.Snapshot(repo.Root)));
        }

        [Fact]
        public void Changed_files_outside_the_allowed_globs_fail()
        {
            var allowSrc = JsonNode.Parse("{ \"type\": \"changedFiles\", \"allow\": [\"src/**\", \"*.sln\"] }")!.AsObject();
            var allowNothing = JsonNode.Parse("{ \"type\": \"changedFiles\", \"allow\": [] }")!.AsObject();

            Assert.Empty(EvalGrader.CheckChangedFiles(allowSrc, new[] { "src/Shop/A.cs", "Shop.sln" }));
            var failure = Assert.Single(EvalGrader.CheckChangedFiles(allowSrc, new[] { "src/A.cs", "tests/T.cs", "README.md" }));
            Assert.Contains("tests/T.cs, README.md", failure);
            Assert.Empty(EvalGrader.CheckChangedFiles(allowNothing, Array.Empty<string>()));
            Assert.Contains("changes nothing", Assert.Single(EvalGrader.CheckChangedFiles(allowNothing, new[] { "a.cs" })));
        }

        [Fact]
        public void Regex_checks_look_at_files_and_the_answer()
        {
            using var repo = new TempRepo();
            repo.Write("src/a.cs", "class A\n{\n    int Total() => 1;\n}\n");
            repo.Write("notes.txt", "Total()");
            var checks = JsonNode.Parse(@"[
  { ""type"": ""match"", ""files"": ""**/*.cs"", ""pattern"": ""int\\s+Total"" },
  { ""type"": ""noMatch"", ""files"": ""**/*.cs"", ""pattern"": ""\\bTotal\\s*\\("" },
  { ""type"": ""responseMatches"", ""pattern"": ""300[,.]?000"" },
  { ""type"": ""responseMatches"", ""pattern"": ""gold"" }
]")!.AsArray();

            var failures = EvalGrader.Check(checks, repo.Root, "Silver from 300,000, Gold from 1,000,000.");

            Assert.Equal(new[] { "src/a.cs:3 still matches /\\bTotal\\s*\\(/" }, failures);
        }

        [Fact]
        public void Hidden_test_files_are_added_to_a_classic_project_file()
        {
            using var repo = new TempRepo();
            var project = "<Project>\r\n  <ItemGroup>\r\n    <Compile Include=\"A.cs\" />\r\n  </ItemGroup>\r\n</Project>\r\n";
            repo.Write("tests/P/P.csproj", project, new UTF8Encoding(true));
            repo.Write("sdk/S/S.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");

            EvalGrader.AddToProject(repo.Root, repo.Path_("tests/P/Hidden/HiddenTests.cs"));
            EvalGrader.AddToProject(repo.Root, repo.Path_("tests/P/Hidden/HiddenTests.cs"));
            EvalGrader.AddToProject(repo.Root, repo.Path_("sdk/S/X.cs"));

            var bytes = File.ReadAllBytes(repo.Path_("tests/P/P.csproj"));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
            Assert.Equal(
                "<Project>\r\n  <ItemGroup>\r\n    <Compile Include=\"A.cs\" />\r\n    <Compile Include=\"Hidden\\HiddenTests.cs\" />\r\n  </ItemGroup>\r\n</Project>\r\n",
                Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
            Assert.Equal("<Project Sdk=\"Microsoft.NET.Sdk\" />\n", repo.Read("sdk/S/S.csproj"));
        }

        [Fact]
        public void The_score_is_the_mean_pass_rate_over_tasks_and_categories()
        {
            var tasks = EvalTask.LoadAll(Path.Combine(RepoRoot(), "evals", "tasks"), null);
            Assert.Equal(new[] { "build", "test" }, tasks.Single(t => t.Name == "bugfix-total").GoalChecks);
            Assert.Empty(tasks.Single(t => t.Name == "understand-grade").GoalChecks);

            static EvalRunner.TaskResult Result(string name, string category, params bool[] passes)
            {
                var result = new EvalRunner.TaskResult(name, category);
                result.Runs.AddRange(passes.Select(p => new EvalRunner.RunResult { Pass = p }));
                return result;
            }

            var (score, categories) = EvalRunner.Score(new[]
            {
                Result("a1", "bugfix", true, true),
                Result("a2", "bugfix", false, false),
                Result("b1", "feature", true, false, false, false),
            });

            Assert.Equal(41.67, Math.Round(score, 2));
            Assert.Equal(50, categories["bugfix"]);
            Assert.Equal(25, categories["feature"]);
        }
    }
}
