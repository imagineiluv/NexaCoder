using System;
using System.Linq;
using System.Collections.Generic;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using System.Threading;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Permissions;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class DeterministicOverflowTests
    {
        sealed class Observer : NullAgentObserver
        {
            public List<string> Reports { get; } = new();
            public override void OnToolResult(ToolCall call, ToolResult result) => Reports.Add(call.Name + ": " + result.Output);
            public override void OnNotice(string message) => Reports.Add(message);
        }
        [Theory]
        [InlineData("public double Compute(int a,int b) => (a+b)/2.0;", true)]
        [InlineData("public double Compute(int a,int b) => (a+b)/2.0; public Unknown MissingType;", false)]
        [InlineData("public decimal Compute(uint a,uint b) => a+b;", true)]
        [InlineData("public int Compute(int a,int b) => unchecked(a+b);", false)]
        [InlineData("public double Compute(int a,int b) => checked(a+b);", false)]
        [InlineData("public double Compute(long a,long b) => a+b;", false)]
        [InlineData("public int Compute(int a,int b) => a+b;", false)]
        [InlineData("public double Compute(int a,int b) => a*b;", false)]
        [InlineData("public double Compute(int a,int b) => Identity(a+b); double Identity(double n)=>n;", false)]
        [InlineData("public double? Compute(int? a,int? b) => a+b;", false)]
        [InlineData("public dynamic Compute(dynamic a,dynamic b) => a+b;", false)]
        [InlineData("public double Compute(Arithmetic a,Arithmetic b) => a+b; public static int operator +(Arithmetic a,Arithmetic b)=>0;", false)]
        [InlineData("public double Compute(int a,int b) => ((double)(a+b))+((double)(a+b));", false)]
        public void Candidate_is_unique_and_has_narrow_typed_contract(string method, bool candidate)
        {
            var tree = CSharpSyntaxTree.ParseText("public class Arithmetic { " + method + " }");
            var compilation = CSharpCompilation.Create("Proof", new[] { tree },
                new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) }, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.Equal(candidate, SemanticEditCheck.TypedAddition(compilation.GetSemanticModel(tree), CancellationToken.None) is not null);
        }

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

        [Theory]
        [InlineData("Fix overflow in Arithmetic.Mean. Modify only src/Logic.cs. Run tests.", true)]
        [InlineData("Fix overflow in Domain.Arithmetic.Mean. Modify only src/Logic.cs. Run tests.", true)]
        [InlineData("Arithmetic.Mean 계산의 정수 오버플로를 수정하세요. Logic.cs만 바꾸세요. 테스트를 실행해 확인하세요.", true)]
        [InlineData("Fix overflow in Arithmetic.Different. Modify only src/Logic.cs. Run tests.", false)]
        [InlineData("Fix overflow in Mean method. Modify only src/Logic.cs. Run tests.", false)]
        [InlineData("Fix overflow in Arithmetic.Mean and Arithmetic.Different. Modify only src/Logic.cs.", false)]
        public void Explicit_symbol_must_match_exact_candidate(string request, bool accepted)
        {
            var proposal = new TypedOverflowCandidate("src/Logic.cs", "hash", "a+b", "(double)(a)+b")
                { QualifiedSymbol = "Domain.Arithmetic.Mean", UniqueShortSymbol = "Arithmetic.Mean" };
            Assert.Equal(accepted, CodingAgent.MatchesTypedRequest(request, proposal));
        }

        [Theory]
        [InlineData("Arithmetic.Mean 계산의 정수 오버플로를 수정하세요. Logic.cs만 바꾸세요. 테스트를 실행해 확인하세요.", true)]
        [InlineData("Fix overflow. Modify only src/Logic.cs. Do not run tests.", false)]
        [InlineData("Fix overflow. Do not change production code.", false)]
        public void Typed_evidence_admission_obeys_explicit_request_and_prohibitions(string request, bool accepted)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig(); config.Agent.Profile = "small"; config.Build.Verify = "test";
            Assert.Equal(accepted, RepairEvidence.ForTypedOverflow(request, repo.Context(config: config), building: true) is not null);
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

        [Fact]
        public async Task Actual_dotnet_baseline_exact_failures_and_full_regression_verify_one_candidate()
        {
            using var repo = new TempRepo();
            repo.Write("NuGet.Config", "<configuration><packageSources><clear/></packageSources></configuration>");
            repo.Write("src/Domain.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
            repo.Write("tests/Domain.Tests.csproj", @"<Project Sdk=""Microsoft.NET.Sdk""><PropertyGroup><TargetFramework>net8.0</TargetFramework><IsTestProject>true</IsTestProject><DebugType>portable</DebugType></PropertyGroup>
<ItemGroup><ProjectReference Include=""../src/Domain.csproj""/><PackageReference Include=""Microsoft.NET.Test.Sdk"" Version=""17.11.1""/><PackageReference Include=""xunit"" Version=""2.4.2""/><PackageReference Include=""xunit.runner.visualstudio"" Version=""2.4.5""/></ItemGroup></Project>");
            const string source = "namespace Domain { public static class Arithmetic { public static double Mean(int a,int b) => (a+b)/2.0; } }";
            const string oracle = @"using Xunit;
using Domain;
public class DomainTests {
 [Fact] public void MaxPair() => Assert.Equal((double)int.MaxValue, Arithmetic.Mean(int.MaxValue,int.MaxValue));
 [Fact] public void MinPair() => Assert.Equal((double)int.MinValue, Arithmetic.Mean(int.MinValue,int.MinValue));
 [Fact] public void OrdinaryPair() => Assert.Equal(1.5, Arithmetic.Mean(1,2));
}";
            repo.Write("src/Logic.cs", source); repo.Write("tests/DomainTests.cs", oracle);
            var sdk = await Toolchain.FindDotnetSdkAsync(CancellationToken.None);
            Assert.NotNull(sdk);
            var restore = await ProcessRunner.RunAsync(sdk!, "restore tests/Domain.Tests.csproj --configfile NuGet.Config", repo.Root, TimeSpan.FromMinutes(2), CancellationToken.None);
            Assert.Equal(0, restore.ExitCode);
            var config = new NexaConfig(); config.Agent.Profile = "small"; config.Agent.EditVotes = 1; config.Build.Verify = "test";
            config.Agent.SelfReview = false; config.Build.Target = "tests/Domain.Tests.csproj";
            var llm = new ScriptedLlm(); for (int i = 0; i < 15; i++) llm.ThenAnswer("Fallback.");
            var context = repo.Context(config: config);
            var tools = StandardTools.Create();
            var provider = (ITypedOverflowProvider)tools.Find("read")!;
            var candidate = await provider.FindAsync(context, repo.Path_("src/Logic.cs"), CancellationToken.None);
            var analysis = await new SemanticEditCheck(new SemanticWorkspace()).AnalyzeAsync(repo.Root, context.Walker, repo.Path_("src/Logic.cs"), null, CancellationToken.None);
            Assert.True(candidate is not null, "No semantic candidate: " + analysis.Errors + " " + analysis.Incomplete);
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""))
            { TestSourceProof = TestWriter.ProvesTestSource, TestNamesForFile = TestWriter.MethodNames };
            var observer = new Observer();
            var result = await agent.RunAsync("Arithmetic.Mean 계산의 정수 오버플로를 수정하세요. 기존 공개 메서드와 소수 계산을 유지하고 제품 코드 Logic.cs만 바꾸세요. 테스트를 실행해 확인하세요.", observer, CancellationToken.None);
            Assert.True(result.Reason == AgentStopReason.Completed && llm.Requests.Count == 0,
                result.Reason + " " + result.FinalText + "\nJob full=" + context.Verification.LastJob?.IsFullTestScope + ", fingerprint=" + (context.Verification.LastReport?.InputFingerprint != null) +
                "\nCases: " + string.Join("\n", context.Verification.LastReport?.Tests?.Cases.Select(c => c.MethodName + " source=" + c.Source + " stack=" + c.StackTrace) ?? Array.Empty<string>()) +
                "\nHashes: " + string.Join(",", context.Verification.LastReport?.Tests?.AssemblyHashes.Keys.AsEnumerable() ?? Array.Empty<string>()) +
                "\nPDB: " + string.Join(",", context.Verification.LastReport?.Tests?.DebugSymbolHashes.Keys.AsEnumerable() ?? Array.Empty<string>()) +
                "\n" + string.Join("\n", observer.Reports) + "\nHistory:\n" + string.Join("\n", agent.Session.History.Select(m => m.Content)));
            Assert.Empty(llm.Requests);
            Assert.Equal(1, context.Stats["repair.typedVerified"]);
            Assert.Equal(3, observer.Reports.Count(r => r.StartsWith("test:", StringComparison.Ordinal)));
            Assert.Contains(observer.Reports, r => r.Contains("2 failed, 1 passed"));
            Assert.Contains(observer.Reports, r => r.Contains("Scoped tests passed"));
            Assert.Equal(oracle, repo.Read("tests/DomainTests.cs"));
            Assert.Contains("(double)(a)", repo.Read("src/Logic.cs"));
            Assert.Equal(3, context.Verification.LastReport!.Tests!.Passed);
            Assert.Equal("test", context.Verification.Verified(context.Backups));
        }
    }
}
