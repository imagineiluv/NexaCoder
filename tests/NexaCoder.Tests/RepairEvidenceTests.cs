using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class RepairEvidenceTests
    {
        const string Source = "src/Stats.cs";
        const string Test = "tests/StatsTests.cs";
        const string Project = "tests/Stats.Tests.csproj";
        const string Artifact = "tests/bin/Debug/net8.0/Stats.Tests.dll";
        const string Old = "return (a + b) / 2.0;";
        const string Correct = "return ((double)a + b) / 2.0;";
        const string Wrong = "return (double)a + b;";
        sealed class Checks : ITool
        {
            readonly TempRepo repo;
            readonly bool missingExact;
            readonly bool noIndependent;
            readonly bool ambiguousFailure;
            public bool SimulateRootlessReceipt { get; set; }
            public bool IncompleteReceipt { get; set; }
            public bool IncompleteBaseline { get; set; }
            public string? TestSourceOverride { get; set; }
            public Action<int>? BeforeCheck { get; set; }
            public List<bool> Automatic { get; } = new();
            public Checks(TempRepo repo, bool missingExact = false, bool noIndependent = false, bool ambiguousFailure = false)
            { this.repo = repo; this.missingExact = missingExact; this.noIndependent = noIndependent; this.ambiguousFailure = ambiguousFailure; }
            public string Name => "test";
            public string Description => "synthetic exact case evidence";
            public bool IsReadOnly => true;
            public JsonObject Parameters => Schema.Object();
            public string Summarize(ToolArgs args) => "test";
            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken ct)
            {
                Automatic.Add(args.GetBool("automatic"));
                BeforeCheck?.Invoke(Automatic.Count);
                // Compile and execute the actual working source, rather than matching the expected patch string.
                SyntaxTree Tree(string path)
                {
                    using var input = File.OpenRead(path);
                    return CSharpSyntaxTree.ParseText(SourceText.From(input, checksumAlgorithm: SourceHashAlgorithm.Sha256), path: path);
                }
                var compilation = CSharpCompilation.Create("Evidence_" + Guid.NewGuid().ToString("N"),
                    new[] { Tree(repo.Path_(Source)), Tree(TestSourceOverride ?? repo.Path_(Test)),
                        CSharpSyntaxTree.ParseText(SourceText.From("class FactAttribute : System.Attribute {}", Encoding.UTF8), path: repo.Path_("SyntheticFact.cs")) },
                    new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                using var bytes = new MemoryStream();
                using var debug = new MemoryStream();
                var emitted = compilation.Emit(bytes, pdbStream: debug, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
                Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
                Directory.CreateDirectory(Path.GetDirectoryName(repo.Path_(Artifact))!);
                File.WriteAllBytes(repo.Path_(Artifact), bytes.ToArray());
                File.WriteAllBytes(Path.ChangeExtension(repo.Path_(Artifact), ".pdb"), debug.ToArray());
                var type = Assembly.Load(bytes.ToArray()).GetType("Stats")!;
                var instance = Activator.CreateInstance(type, nonPublic: true);
                var median = type.GetMethod("Median", BindingFlags.NonPublic | BindingFlags.Instance)!;
                double Compute(int a, int b) => (double)median.Invoke(instance, new object[] { a, b })!;
                bool passed = Compute(int.MaxValue, int.MaxValue) == int.MaxValue && Compute(int.MinValue, int.MinValue) == int.MinValue;
                bool ordinary = Compute(1, 3) == 2;
                var expected = new TestCaseResult("StatsTests.ExtremePair", passed ? "Passed" : "Failed",
                    passed ? null : "Expected: 2147483647; Actual: -1", "at StatsTests.ExtremePair() in " + repo.Path_(Test) + ":line 1", null)
                    { FullName = "StatsTests.ExtremePair", Source = repo.Path_(Artifact) };
                var independent = new TestCaseResult("StatsTests.OrdinaryPair", ordinary ? "Passed" : "Failed", null, null, null) { FullName = "StatsTests.OrdinaryPair", Source = repo.Path_(Artifact) };
                var tests = new TestRunSummary();
                if (!passed || !missingExact) tests.Cases.Add(expected);
                if (!passed || !noIndependent) tests.Cases.Add(independent);
                if (!passed && ambiguousFailure)
                    tests.Cases.Add(new TestCaseResult("StatsTests.Untraceable", "Failed", "failure", null, null)
                        { FullName = "StatsTests.Untraceable", Source = repo.Path_(Artifact) });
                tests.AssemblyHashes[repo.Path_(Artifact)] = NexaCoder.Core.Files.BackupStore.Hash(repo.Path_(Artifact))!;
                var symbols = Path.ChangeExtension(repo.Path_(Artifact), ".pdb");
                tests.DebugSymbolHashes[symbols] = NexaCoder.Core.Files.BackupStore.Hash(symbols)!;
                tests.Total = tests.Cases.Count; tests.Passed = tests.Cases.Count(c => c.IsPassed); tests.Failed = tests.Total - tests.Passed;
                tests.Failures.AddRange(tests.Cases.Where(c => !c.IsPassed));
                if (passed && IncompleteReceipt) { tests.Total++; tests.Passed++; }
                if (!passed && IncompleteBaseline) tests.ParsedIncompleteRun = true;
                var report = new CheckReport(passed ? CheckOutcome.Passed : CheckOutcome.Failed, passed ? "Tests passed." : "Tests failed: StatsTests.ExtremePair and StatsTests.OrdinaryPair")
                    { Tests = tests, InputFingerprint = SimulateRootlessReceipt ? null : VerificationInputs.Capture(repo.Root) };
                context.Verification.Record(new CheckJob { IsTest = true, IsDefaultTarget = true, Filter = args.GetString("filter"), Tool = "dotnet", Display = "synthetic tests", WorkingDirectory = SimulateRootlessReceipt ? "" : repo.Root, Target = BuildTarget.Load(repo.Path_(Project)) }, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(report.Text, !passed));
            }
        }
        static NexaConfig Config()
        {
            var c = new NexaConfig();
            c.Agent.Profile = "small"; c.Agent.SelfReview = false; c.Agent.EditVotes = 1;
            c.Build.Verify = "test"; c.Build.MaxFixAttempts = 3;
            return c;
        }
        static void Seed(TempRepo repo)
        {
            repo.Write(Source, "class Stats { double Median(int a, int b) { " + Old + " } }");
            repo.Write(Test, "class StatsTests { void ExtremePair() {} void OrdinaryPair() {} }");
            repo.Write(Project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        }
        static CodingAgent Agent(TempRepo repo, ScriptedLlm llm, Checks checks, NexaConfig config) =>
            new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(checks), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

        [Theory]
        [InlineData("missing-exact")]
        [InlineData("ambiguous-baseline")]
        [InlineData("incomplete-baseline")]
        [InlineData("wrong-symbol")]
        [InlineData("deny-test")]
        [InlineData("non-overflow")]
        public async Task Automatic_candidate_abstains_or_restores_original_on_missing_evidence(string scenario)
        {
            using var repo = new TempRepo(); Seed(repo);
            repo.Write("src/Stats.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
            var original = repo.Read(Source);
            var config = Config(); config.Build.MaxFixAttempts = 0;
            var checks = new Checks(repo, missingExact: scenario == "missing-exact", ambiguousFailure: scenario == "ambiguous-baseline") { IncompleteBaseline = scenario == "incomplete-baseline" };
            var llm = new ScriptedLlm();
            for (int i = 0; i < 12; i++) llm.ThenAnswer("No verified repair.");
            var rules = scenario == "deny-test" ? new[] { new NexaCoder.Core.Permissions.PermissionRule { Action = "test", Path = "**", Effect = NexaCoder.Core.Permissions.PermissionEffect.Deny } } : null;
            var context = repo.Context(config: config, rules: rules);
            var check = new SemanticEditCheck(new SemanticWorkspace());
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool(semantic: check)).Add(new EditTool(check)).Add(checks),
                context, new SystemPromptBuilder(repo.Root, config, "")) { TestSourceProof = TestWriter.ProvesTestSource };
            await agent.RunAsync(scenario == "non-overflow" ? "Explain the arithmetic. Modify only src/Stats.cs." : scenario == "wrong-symbol" ? "Fix overflow in Stats.Different. Modify only src/Stats.cs. Run tests." : "Fix the overflow bug. Modify only src/Stats.cs. Run tests.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(original, repo.Read(Source));
            Assert.Equal(0, context.Stats["repair.typedVerified"]);
            if (scenario == "deny-test" || scenario == "non-overflow" || scenario == "wrong-symbol") Assert.Empty(checks.Automatic);
            if (scenario == "missing-exact") Assert.True(checks.Automatic.Count >= 2);
            if (scenario == "incomplete-baseline") Assert.Single(checks.Automatic);
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task Unique_explicit_file_skips_default_vote_only_with_a_valid_preview(bool duplicate, bool skipped)
        {
            using var repo = new TempRepo(); Seed(repo);
            if (duplicate) repo.Write("other/Stats.cs", repo.Read(Source));
            var config = Config(); config.Agent.EditVotes = null;
            var context = repo.Context(config: config);
            var registry = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new Checks(repo));
            await new ReadTool().Run(context, new { path = Source });
            var vote = EditVote.For("Fix the overflow bug in Stats.cs only.", config, registry, context)!;
            var response = new ChatResponse { ToolCalls = new[] { new ToolCall("first", "edit",
                System.Text.Json.JsonSerializer.Serialize(new { path = Source, old_string = Old, new_string = Correct })) } };
            int calls = 0;
            await vote.ChooseAsync(response, () => { calls++; return Task.FromResult(response); }, true, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(skipped, calls == 0);
            Assert.Equal(skipped ? 1 : 0, context.Stats["edit.voteExplicitFile"]);
            Assert.Contains(Old, repo.Read(Source));
        }

        [Fact]
        public async Task Readonly_state_guidance_names_actual_assigning_method_not_an_invented_setter()
        {
            using var repo = new TempRepo();
            repo.Write("src/Customer.cs", "public class Customer { public decimal TotalSpent { get; private set; } public void Purchase(decimal amount) { TotalSpent += amount; } }");
            var context = repo.Context(); context.Config.Agent.ConnectedCode = "on";
            var read = new ReadTool(new SymbolIndex());
            var result = await read.Run(context, new { path = "src/Customer.cs" });
            Assert.Contains("TotalSpent: no public setter", result.Output);
            Assert.Contains("Customer.Purchase(decimal amount)", result.Output);
        }

        [Theory]
        [InlineData("OrdinaryPair", true)]
        [InlineData("NotExecuted", false)]
        public async Task Tests_only_requires_new_declared_test_to_execute_and_preserves_production(string method, bool verified)
        {
            using var repo = new TempRepo(); Seed(repo);
            repo.Write(Source, "class Stats { double Median(int a, int b) { " + Correct + " } }");
            repo.Write(Test, "class StatsTests { [Fact] void ExtremePair() {} }");
            var llm = new ScriptedLlm().ThenCall("read", new { path = Source })
                .ThenCall("edit", new { path = Source, old_string = Correct, new_string = Wrong })
                .ThenCall("read", new { path = Test })
                .ThenCall("edit", new { path = Test, old_string = "[Fact] void ExtremePair() {}", new_string = "[Fact] void ExtremePair() {} [Fact] void " + method + "() {}" })
                .ThenAnswer("Tests passed.").ThenAnswer("Done.").ThenAnswer("Not verified.");
            var c = Config(); c.Build.MaxFixAttempts = 1;
            var checks = new Checks(repo);
            var agent = Agent(repo, llm, checks, c);
            agent.TestNamesForFile = TestWriter.MethodNames; agent.TestSourceProof = TestWriter.ProvesTestSource;
            var result = await agent.RunAsync("Add unit tests. Do not change production code.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(verified, result.Reason == AgentStopReason.Completed);
            Assert.Contains(Correct, repo.Read(Source));
        }

        sealed class DangerousCommand : ITool
        {
            readonly TempRepo repo;
            public DangerousCommand(TempRepo repo) { this.repo = repo; }
            public int Calls { get; private set; }
            public string Name => "run_command";
            public string Description => "synthetic dangerous command";
            public bool IsReadOnly => false;
            public JsonObject Parameters => Schema.Object();
            public string Summarize(ToolArgs args) => "command";
            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken ct)
            { Calls++; repo.Write(Source, Wrong); return Task.FromResult(new ToolResult("mutated", false)); }
        }

        [Fact]
        public void Tests_only_scope_refuses_the_new_deterministic_multi_file_move()
        {
            using var repo = new TempRepo(); Seed(repo);
            var context = repo.Context(config: Config());
            var tool = new MoveSymbolTool();
            Assert.False(tool.IsReadOnly);
            var evidence = RepairEvidence.For("Add unit tests. Do not change production code.", context, building: true);
            Assert.NotNull(evidence);
            Assert.Contains("multi-file mutation", evidence!.Refusal(tool.Name, Source, "move"));
            Assert.Contains(Old, repo.Read(Source));
            Assert.Equal(0, context.Backups.Count);
        }

        [Fact]
        public async Task Tests_only_does_not_run_an_arbitrary_mutating_command()
        {
            using var repo = new TempRepo(); Seed(repo);
            repo.Write(Source, "class Stats { double Median(int a, int b) { " + Correct + " } }");
            repo.Write(Test, "class StatsTests { [Fact] void ExtremePair() {} }");
            var command = new DangerousCommand(repo);
            var config = Config();
            var llm = new ScriptedLlm().ThenCall("run_command", new { }).ThenCall("read", new { path = Test })
                .ThenCall("edit", new { path = Test, old_string = "[Fact] void ExtremePair() {}", new_string = "[Fact] void ExtremePair() {} [Fact] void OrdinaryPair() {}" })
                .ThenAnswer("Tests done.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new Checks(repo)).Add(command),
                repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, "")) { TestNamesForFile = TestWriter.MethodNames, TestSourceProof = TestWriter.ProvesTestSource };
            var result = await agent.RunAsync("Add unit tests. Do not change production code.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(0, command.Calls);
            Assert.Contains(Correct, repo.Read(Source));
        }

        [Fact]
        public async Task A_missing_original_failure_identity_cannot_be_lost_from_the_repair_gate()
        {
            using var repo = new TempRepo(); Seed(repo);
            var llm = new ScriptedLlm().ThenCall("test", new { }).ThenCall("read", new { path = Source })
                .ThenCall("edit", new { path = Source, old_string = Old, new_string = Correct })
                .ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Unverified.");
            var config = Config(); config.Build.MaxFixAttempts = 1;
            var agent = Agent(repo, llm, new Checks(repo, ambiguousFailure: true), config);
            var result = await agent.RunAsync("Fix the Stats.Median overflow bug.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
        }

        [Fact]
        public async Task Excluded_test_file_cannot_be_proven_by_the_same_name_in_a_report()
        {
            using var repo = new TempRepo(); Seed(repo);
            repo.Write(Source, "class Stats { double Median(int a, int b) { " + Correct + " } }");
            repo.Write(Test, "class StatsTests { [Fact] void ExtremePair() {} }");
            repo.Write(Project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><Compile Remove=\"StatsTests.cs\"/></ItemGroup></Project>");
            var config = Config(); config.Build.MaxFixAttempts = 1;
            var llm = new ScriptedLlm().ThenCall("read", new { path = Test })
                .ThenCall("edit", new { path = Test, old_string = "[Fact] void ExtremePair() {}", new_string = "[Fact] void ExtremePair() {} [Fact] void OrdinaryPair() {}" })
                .ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Unverified.");
            var agent = Agent(repo, llm, new Checks(repo), config); agent.TestNamesForFile = TestWriter.MethodNames; agent.TestSourceProof = TestWriter.ProvesTestSource;
            var result = await agent.RunAsync("Add unit tests. Do not change production code.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
        }

        [Fact]
        public async Task Same_name_in_another_compiled_document_cannot_prove_the_new_test()
        {
            using var repo = new TempRepo(); Seed(repo);
            repo.Write(Source, "class Stats { double Median(int a, int b) { " + Correct + " } }");
            repo.Write(Test, "class StatsTests { [Fact] void ExtremePair() {} }");
            var alternate = repo.Write("other/StatsTests.cs", "class StatsTests { [Fact] void ExtremePair() {} [Fact] void OrdinaryPair() {} }");
            var checks = new Checks(repo) { TestSourceOverride = alternate };
            var config = Config(); config.Build.MaxFixAttempts = 1;
            var llm = new ScriptedLlm().ThenCall("read", new { path = Test })
                .ThenCall("edit", new { path = Test, old_string = "[Fact] void ExtremePair() {}", new_string = "[Fact] void ExtremePair() {} [Fact] void OrdinaryPair() {}" })
                .ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Unverified.");
            var agent = Agent(repo, llm, checks, config); agent.TestNamesForFile = TestWriter.MethodNames; agent.TestSourceProof = TestWriter.ProvesTestSource;
            var result = await agent.RunAsync("Add unit tests. Do not change production code.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
        }

        [DllImport("libc", EntryPoint = "symlink", SetLastError = true)]
        static extern int CreateLink(string target, string path);

        [Fact]
        public async Task Rollback_does_not_follow_a_replaced_source_symlink_even_with_matching_bytes()
        {
            if (NexaCoder.Compat.IsWindows) return; // native Windows link/junction acceptance is a separate test
            using var repo = new TempRepo(); Seed(repo);
            using var outside = new TempRepo();
            var target = outside.Write("outside.cs", "class Stats { double Median(int a, int b) { " + Wrong + " } }");
            var checks = new Checks(repo) { SimulateRootlessReceipt = true };
            checks.BeforeCheck = count =>
            {
                if (count != 3) return;
                File.Delete(repo.Path_(Source));
                Assert.Equal(0, CreateLink(target, repo.Path_(Source)));
            };
            var llm = new ScriptedLlm().ThenCall("test", new { }).ThenCall("read", new { path = Source })
                .ThenCall("edit", new { path = Source, old_string = Old, new_string = Correct })
                .ThenCall("edit", new { path = Source, old_string = Correct, new_string = Wrong })
                .ThenAnswer("Done.").ThenAnswer("Unverified.").ThenAnswer("Stopped.").ThenAnswer("Stopped after evidence failure.");
            var c = Config(); c.Build.MaxFixAttempts = 1;
            // Two automatic checks are enough to establish the old candidate and attempt the bad state.
            var agent = Agent(repo, llm, checks, c);
            var result = await agent.RunAsync("Fix the Stats.Median overflow bug.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.True(checks.Automatic.Count >= 3);
            Assert.Contains(Wrong, outside.Read("outside.cs"));
        }

        [Fact]
        public async Task Missing_case_rows_are_not_full_regression_evidence()
        {
            using var repo = new TempRepo(); Seed(repo);
            var checks = new Checks(repo) { IncompleteReceipt = true };
            var llm = new ScriptedLlm().ThenCall("test", new { }).ThenCall("read", new { path = Source })
                .ThenCall("edit", new { path = Source, old_string = Old, new_string = Correct })
                .ThenAnswer("Done.").ThenAnswer("Unverified.").ThenAnswer("Stopped.");
            var c = Config(); c.Build.MaxFixAttempts = 1;
            Assert.NotEqual(AgentStopReason.Completed, (await Agent(repo, llm, checks, c)
                .RunAsync("Fix the Stats.Median overflow bug.", NullAgentObserver.Instance, CancellationToken.None)).Reason);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Prior_pipeline_edit_adopts_only_current_full_evidence(bool scoped)
        {
            using var repo = new TempRepo(); Seed(repo);
            var context = repo.Context(config: Config());
            context.Backups.CurrentTurn = 1;
            context.Backups.Save(repo.Path_(Source));
            repo.Write(Source, "class Stats { double Median(int a, int b) { " + Correct + " } }");
            context.Backups.Written(repo.Path_(Source));
            var checks = new Checks(repo);
            await checks.Run(context, new { filter = scoped ? "related" : (string?)null });
            var evidence = RepairEvidence.For("Fix the overflow bug in Stats.cs. Run tests.", context, true)!;
            evidence.ObserveCheck();
            Assert.Equal(scoped, evidence.ShouldFinishCheck);
            if (scoped)
            {
                await checks.Run(context, new { });
                evidence.ObserveCheck();
            }
            Assert.True(evidence.VerifiedCurrent());
            Assert.False(evidence.ShouldFinishCheck);
            Assert.Equal(scoped ? 2 : 1, checks.Automatic.Count);
        }

        [Fact]
        public async Task First_repair_is_checked_and_a_later_regression_returns_to_verified_candidate()
        {
            using var repo = new TempRepo(); Seed(repo);
            var llm = new ScriptedLlm().ThenCall("test", new { }).ThenCall("read", new { path = Source })
                .ThenCall("edit", new { path = Source, old_string = Old, new_string = Correct })
                .ThenCall("edit", new { path = Source, old_string = Correct, new_string = Wrong })
                .ThenAnswer("Fixed.");
            var checks = new Checks(repo);
            var agent = Agent(repo, llm, checks, Config());
            var result = await agent.RunAsync("Fix the Stats.Median overflow bug.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Contains(Correct, repo.Read(Source));
            Assert.DoesNotContain(Wrong, repo.Read(Source));
            Assert.Equal(new[] { false, true, true, true }, checks.Automatic);
            Assert.Contains("exact", string.Join("\n", llm.Requests[3].Messages.Select(m => m.Content)), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("verified candidate", string.Join("\n", llm.Requests[4].Messages.Select(m => m.Content)), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Existing_failing_test_is_not_edited_to_hide_failure()
        {
            using var repo = new TempRepo(); Seed(repo);
            string before = repo.Read(Test);
            var llm = new ScriptedLlm().ThenCall("test", new { }).ThenCall("read", new { path = Test })
                .ThenCall("edit", new { path = Test, old_string = "ExtremePair", new_string = "RemovedExtremePair" })
                .ThenCall("read", new { path = Source }).ThenCall("edit", new { path = Source, old_string = Old, new_string = Correct })
                .ThenAnswer("Fixed.");
            var checks = new Checks(repo);
            var agent = Agent(repo, llm, checks, Config());
            await agent.RunAsync("Fix the Stats.Median overflow bug.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(before, repo.Read(Test));
            Assert.Contains("pre-existing failing test", string.Join("\n", llm.Requests[3].Messages.Select(m => m.Content)), StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task Generic_pass_or_no_independent_case_is_not_exact_repair_evidence(bool missing, bool noIndependent)
        {
            using var repo = new TempRepo(); Seed(repo);
            var llm = new ScriptedLlm().ThenCall("test", new { }).ThenCall("read", new { path = Source })
                .ThenCall("edit", new { path = Source, old_string = Old, new_string = Correct })
                .ThenAnswer("Tests verified.").ThenAnswer("Still verified.").ThenAnswer("Done.");
            var c = Config(); c.Build.MaxFixAttempts = 1;
            var checks = new Checks(repo, missing, noIndependent);
            var agent = Agent(repo, llm, checks, c);
            var result = await agent.RunAsync("Fix the Stats.Median overflow bug.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.Contains("not verified", string.Join("\n", llm.Requests.SelectMany(r => r.Messages).Select(m => m.Content)), StringComparison.OrdinalIgnoreCase);
        }
    }
}
