using System;
using System.Collections.Generic;
using System.Text.Json;
using NexaCoder.Core.Build;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What a result file (.trx) says about a run, and what the restored packages say about a project.</summary>
    public sealed class TestReceiptTests
    {
        [Theory]
        [InlineData("Failed", "Failed", "", "2", true)]
        [InlineData("Failed", "Failed", "<RunInfo outcome='Error'><Text>host crashed</Text></RunInfo>", "2", false)]
        [InlineData("Failed", "Failed", "<RunInfo outcome='Error'><Text>[xUnit.net 00:00:01.40]     A [FAIL]</Text></RunInfo>", "2", true)]
        [InlineData("Failed", "Failed", "<RunInfo outcome='Error'><Text>[xUnit.net 00:00:01.40]     B [FAIL]</Text></RunInfo>", "2", false)]
        [InlineData("Failed", "Timeout", "", "2", false)]
        [InlineData("Aborted", "Failed", "", "2", false)]
        [InlineData("Failed", "Failed", "", "3", false)]
        public void Ordinary_assertion_failure_receipt_requires_complete_counters_and_no_run_failure(string run, string row, string info, string total, bool accepted)
        {
            var trx = $"<TestRun><Results><UnitTestResult testName='A' outcome='{row}'/><UnitTestResult testName='B' outcome='Passed'/></Results><ResultSummary outcome='{run}'><Counters total='{total}' executed='2' passed='1' failed='1'/>{info}</ResultSummary></TestRun>";
            var summary = TrxReader.Parse(trx);
            Assert.True(summary.RunFailed); // compatibility
            Assert.Equal(accepted, summary.CaseFailuresOnly);
        }

        [Theory]
        [InlineData("Completed")]
        [InlineData("Passed")]
        public void Failed_rows_with_nominally_completed_summary_are_incomplete_even_without_runfailed(string outcome)
        {
            var summary = TrxReader.Parse($"<TestRun><Results><UnitTestResult testName='A' outcome='Failed'/><UnitTestResult testName='B' outcome='Passed'/></Results><ResultSummary outcome='{outcome}'><Counters total='2' executed='2' passed='1' failed='1'/></ResultSummary></TestRun>");
            Assert.False(summary.RunFailed);
            Assert.True(summary.ParsedIncompleteRun);
            Assert.False(summary.CaseFailuresOnly);
        }

        [Fact]
        public void Restored_assets_use_native_paths_and_exclude_intermediate_sources()
        {
            using var repo = new TempRepo();
            var package = repo.Write("packages/dependency/1.0.0/lib/net8.0/Dependency.dll", "");
            var json = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["packageFolders"] = new Dictionary<string, object> { [repo.Path_("packages")] = new { } },
                ["libraries"] = new Dictionary<string, object> { ["Dependency/1.0.0"] = new { type = "package", path = "dependency/1.0.0" } },
                ["targets"] = new Dictionary<string, object> { ["net8.0"] = new Dictionary<string, object>
                {
                    ["Dependency/1.0.0"] = new { type = "package", compile = new Dictionary<string, object> { ["lib/net8.0/Dependency.dll"] = new { } } }
                } }
            });
            var problems = new List<string>();
            var assets = AssetsFile.Parse(json, "net8.0", problems);
            Assert.Empty(problems);
            Assert.Contains(package, assets.CompileAssemblies);
            repo.Write("app/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Dependency\" Version=\"1.0.0\"/></ItemGroup></Project>");
            var source = repo.Write("app/Source.cs", "class Real {}");
            repo.Write("app/obj/Generated.cs", "class Generated {}");
            repo.Write("app/obj/project.assets.json", json);
            var project = ProjectReader.Read(repo.Path_("app/App.csproj"), repo.Root);
            Assert.Contains(source, project.SourceFiles);
            Assert.DoesNotContain(project.SourceFiles, path => path.EndsWith("Generated.cs", StringComparison.Ordinal));
            Assert.DoesNotContain(project.Problems, p => p.Contains("project.assets.json not found") || p.Contains("restored packages missing"));
        }
    }
}
