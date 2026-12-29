using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Tools;
using NexaCoder.Core.Config;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Tools;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class TypedRepairTests
    {
        static (CSharpCompilation Compilation, SemanticModel Model) Compile(string text)
        {
            var tree = CSharpSyntaxTree.ParseText(text, path: "Synthetic.cs");
            var compilation = CSharpCompilation.Create("Synthetic_" + Guid.NewGuid().ToString("N"),
                new[] { tree }, new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            return (compilation, compilation.GetSemanticModel(tree));
        }
        [Fact]
        public void Delayed_conversion_recipe_preserves_outer_expression_and_both_extremes()
        {
            const string before = "public class Arithmetic { public static double Mean(int a,int b) => (a + b) / 2.0; }";
            using (var original = new MemoryStream())
            {
                Assert.True(Compile(before).Compilation.Emit(original).Success);
                var wrong = Assembly.Load(original.ToArray()).GetType("Arithmetic")!.GetMethod("Mean")!;
                Assert.NotEqual((double)int.MaxValue, (double)wrong.Invoke(null, new object[] { int.MaxValue, int.MaxValue })!);
                Assert.NotEqual((double)int.MinValue, (double)wrong.Invoke(null, new object[] { int.MinValue, int.MinValue })!);
            }
            var hint = SemanticEditCheck.OverflowHint(Compile(before).Model, 1, 1, CancellationToken.None);
            Assert.NotNull(hint);
            Assert.Contains("old_string = a + b, new_string = (double)(a)+ b", hint);
            var fixedText = before.Replace("a + b", "(double)(a)+ b");
            using var stream = new MemoryStream();
            var result = Compile(fixedText).Compilation.Emit(stream);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            var mean = Assembly.Load(stream.ToArray()).GetType("Arithmetic")!.GetMethod("Mean")!;
            double Run(int a, int b) => (double)mean.Invoke(null, new object[]{a,b})!;
            Assert.Equal((double)int.MaxValue, Run(int.MaxValue, int.MaxValue));
            Assert.Equal((double)int.MinValue, Run(int.MinValue, int.MinValue));
            Assert.Equal(1.5, Run(1,2));
        }
        [Theory]
        [InlineData("public int Sum(int a,int b) => unchecked(a+b);")]
        [InlineData("public double Sum(int a,int b) => unchecked(a+b);")]
        [InlineData("public double Sum(long a,long b) => a+b;")]
        [InlineData("public double Sum(int a,int b) => a/b;")]
        [InlineData("public double Sum(int a,int b) => Identity(a+b); public double Identity(double n) => n;")]
        [InlineData("public double Sum(int a,int b) => (double)a + b;")]
        [InlineData("public double Sum(int a,int b) => ((double)(a+b))+((double)(a-b));")]
        public void Ambiguous_or_intentional_arithmetic_is_not_proposed(string method)
        {
            Assert.Null(SemanticEditCheck.OverflowHint(Compile("public class Arithmetic { "+method+" }").Model,1,1,CancellationToken.None));
        }
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Scoped_test_preflight_rejects_inaccessible_property_before_write(bool existing)
        {
            using var repo = new TempRepo();
            const string project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>";
            repo.Write("src/Domain/Domain.csproj", project);
            repo.Write("src/Domain/Account.cs", "public class Account { public int Balance { get; internal set; } } public class Service { public void Credit(Account a,int n) { a.Balance += n; } }");
            repo.Write("tests/Checks/Checks.csproj", project.Replace("</Project>", "<ItemGroup><ProjectReference Include=\"../../src/Domain/Domain.csproj\"/></ItemGroup></Project>"));
            repo.Write("tests/Checks/Existing.cs", "public class Existing {}");
            const string file = "tests/Checks/AccountTests.cs";
            const string old = "class AccountTests { void Run(Account a) { } }";
            const string invalid = "class AccountTests { void Run(Account a) { a.Balance=10; } }";
            var config = new NexaConfig(); config.Agent.Profile = "small"; config.Agent.SemanticCheck = "warn";
            var context = repo.Context(config: config);
            context.CurrentRequest = "Add unit tests. Do not change production code.";
            var check = new SemanticEditCheck(new SemanticWorkspace());
            if (existing)
            {
                repo.Write(file, old);
                await new ReadTool().Run(context, new { path = file });
            }
            var result = existing ? await new EditTool(check).Run(context, new { path = file, old_string = old, new_string = invalid }) :
                await new WriteTool(check).Run(context, new { path = file, content = invalid });
            Assert.True(result.IsError, result.Output);
            Assert.Contains("Service.Credit", result.Output);
            Assert.Contains("CS0272", result.Output);
            Assert.Equal(existing, File.Exists(repo.Path_(file)));
            if (existing) Assert.Equal(old, repo.Read(file));
            // Real legal API, not a guessed setter.
            var good = "class AccountTests { void Run(Account a) { new Service().Credit(a,10); } }";
            var accepted = existing ? await new EditTool(check).Run(context, new { path = file, old_string = old, new_string = good }) :
                await new WriteTool(check).Run(context, new { path = file, content = good });
            Assert.False(accepted.IsError, accepted.Output);
            Assert.Equal(good, repo.Read(file));
        }
        [Fact]
        public async Task Explicit_overflow_read_supplies_typed_recipe_without_mutation()
        {
            using var repo = new TempRepo();
            repo.Write("Domain.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
            const string source = "public class Arithmetic { public double Mean(int a,int b) { double total = a+b; return total / 2.0; } }";
            repo.Write("Arithmetic.cs", source);
            var config = new NexaConfig(); config.Agent.Profile = "small";
            var context = repo.Context(config: config);
            context.CurrentRequest = "Fix the overflow bug in Arithmetic.cs.";
            var result = await new ReadTool(semantic: new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "Arithmetic.cs" });
            Assert.Contains("Typed overflow candidate", result.Output);
            Assert.Contains("a+b", result.Output);
            Assert.Equal(source, repo.Read("Arithmetic.cs"));
            Assert.Equal(0, context.Backups.Count);
            var ordinary = repo.Context(config: config);
            ordinary.CurrentRequest = "Explain the code in Arithmetic.cs.";
            var plain = await new ReadTool(semantic: new SemanticEditCheck(new SemanticWorkspace())).Run(ordinary, new { path = "Arithmetic.cs" });
            Assert.DoesNotContain("Typed overflow candidate", plain.Output);
        }

        [Fact]
        public async Task Repeated_distinct_noop_edits_stop_without_claiming_a_repair()
        {
            using var repo = new TempRepo();
            const string source = "class Arithmetic { int Compute(int a,int b) => a+b; }";
            repo.Write("Arithmetic.cs", source);
            var config = new NexaConfig(); config.Agent.Profile = "small"; config.Agent.EditVotes = 1; config.Build.Verify = "test"; config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Arithmetic.cs" });
            foreach (var text in new[] { "a+b", "Compute", "Arithmetic", "int a,int b" })
                llm.ThenCall("edit", new { path = "Arithmetic.cs", old_string = text, new_string = text });
            var registry = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new TestTool());
            var agent = new CodingAgent(llm, registry, repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync("Fix the arithmetic overflow bug.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.DoomLoop, result.Reason);
            Assert.Contains("No new repair is verified", result.FinalText);
            Assert.Equal(source, repo.Read("Arithmetic.cs"));
        }

        [Fact]
        public void Distinct_unchanged_edits_accumulate_until_real_progress()
        {
            var detector = new NexaCoder.Core.Agent.StuckDetector();
            Assert.Equal(1, detector.NoProgress("source.cs", true));
            Assert.Equal(2, detector.NoProgress("source.cs", true));
            Assert.Equal(3, detector.NoProgress("source.cs", true));
            Assert.Equal(4, detector.NoProgress("source.cs", true));
            Assert.Equal(0, detector.NoProgress("source.cs", false));
            Assert.Equal(1, detector.NoProgress("source.cs", true));
        }
        [Fact]
        public void Legal_public_cross_type_method_is_grounded_in_semantic_assignment()
        {
            const string source = "public class Account { public decimal Balance { get; private set; } public void Credit(decimal value) { Balance += value; } } public class Other { public decimal Balance {get;set;} public void Wrong(decimal v) { Balance=v; } }";
            var (compilation, model) = Compile(source);
            var type = compilation.GetTypeByMetadataName("Account")!;
            var property = (IPropertySymbol)type.GetMembers("Balance").Single();
            string result = SemanticEditCheck.StateMutators(model, property, CancellationToken.None);
            Assert.Contains("Account.Credit(decimal)", result);
            Assert.DoesNotContain("Other.Wrong", result);
        }
    }
}
