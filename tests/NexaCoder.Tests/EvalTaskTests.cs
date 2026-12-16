using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexaCoder.Cli;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Keeps evals/tasks consistent: every task parses, names real files, and is not already solved.</summary>
    public class EvalTaskTests
    {
        static readonly HashSet<string> KnownChecks = new HashSet<string> { "fileContains", "fileNotContains", "csharpValid", "responseContains" };

        internal static string RepoRoot()
        {
            var dir = AppContext.BaseDirectory;
            while (dir is not null && !File.Exists(Path.Combine(dir, "NexaCoder.sln"))) dir = Path.GetDirectoryName(dir);
            return dir ?? throw new InvalidOperationException("NexaCoder.sln not found above the test output folder.");
        }

        public static IEnumerable<object[]> Tasks() =>
            Directory.GetDirectories(Path.Combine(RepoRoot(), "evals", "tasks")).OrderBy(t => t, StringComparer.Ordinal).Select(t => new object[] { t });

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
        public void Task_is_well_formed_and_unsolved(string taskDir)
        {
            var task = JsonNode.Parse(File.ReadAllText(Path.Combine(taskDir, "task.json")), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!;
            Assert.False(string.IsNullOrWhiteSpace(task["prompt"]?.ToString()));
            var repo = Path.Combine(taskDir, "repo");
            Assert.True(Directory.Exists(repo));

            var checks = Assert.IsType<JsonArray>(task["checks"]);
            Assert.NotEmpty(checks);
            foreach (var check in checks)
            {
                Assert.Contains(check!["type"]!.ToString(), KnownChecks);
                if (check["path"]?.ToString() is { } path && check["type"]!.ToString() != "fileNotContains")
                {
                    Assert.True(File.Exists(Path.Combine(repo, path)), $"{path} is missing in {repo}");
                }
            }

            // The untouched fixture plus an empty answer must fail, or the task proves nothing.
            Assert.NotEmpty(EvalRunner.Check(checks, repo, ""));
        }
    }
}
