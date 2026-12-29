using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>
    /// An 8B model finished a feature, then wrote tests that nobody had asked for. They did not compile, it did not get them right until its time was up,
    /// and with them the finished feature did not build either.
    /// </summary>
    public class TestsPutBackTests
    {
        const string Broken = "class CalcTests { Nope _calc; }\n";
        const string Tests = "class CalcTests { }\n";

        /// <summary>Stands in for the build tool: a file with the word Nope does not compile.</summary>
        sealed class NopeBuild : ITool
        {
            public string Name => "build";
            public string Description => "fake build";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "build";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                var errors = System.IO.Directory.GetFiles(context.Root, "*.cs", System.IO.SearchOption.AllDirectories)
                    .Where(f => !f.Contains(".nexacoder") && System.IO.File.ReadAllText(f).Contains("Nope"))
                    .Select(f => new BuildDiagnostic("error", "CS0246", "The type or namespace name 'Nope' could not be found", f, 1, 1, null, null)).ToList();
                var text = errors.Count == 0 ? "Build succeeded: fake." : "Build FAILED: fake.\n" + string.Join("\n", errors.Select(e => e.File + "(1,1): error CS0246"));
                context.Verification.Record(new CheckJob { Display = "fake", IsDefaultTarget = true }, new CheckReport(errors.Count == 0 ? CheckOutcome.Passed : CheckOutcome.Failed, text) { Diagnostics = errors }, context.Backups.Version);
                return Task.FromResult(new ToolResult(text, errors.Count > 0));
            }
        }

        sealed class Recorder : NullAgentObserver
        {
            public List<string> Notices { get; } = new();
            public override void OnNotice(string message) => Notices.Add(message);
        }

        static async Task<(string Answer, int PutBack, Recorder Observer)> Run(TempRepo repo, string request, string code, string test)
        {
            repo.Write("src/Calc.cs", "class Calc { int Add(int a, int b) => a + b; }\n");
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b;", new_string = "a + b; " + code })
                .ThenCall("read", new { path = "tests/CalcTests.cs" })
                .ThenCall("write", new { path = "tests/CalcTests.cs", content = test });
            for (int i = 0; i < 10; i++) llm.ThenAnswer("Added Twice.");
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool()).Add(new NopeBuild());
            var observer = new Recorder();
            var result = await new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, "")).RunAsync(request, observer, CancellationToken.None);
            return (result.FinalText, context.Stats[AgentStats.TestsPutBack], observer);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Tests_nobody_asked_for_do_not_take_the_feature_down(bool wereThere)
        {
            using var repo = new TempRepo();
            if (wereThere) repo.Write("tests/CalcTests.cs", Tests);

            var (answer, putBack, observer) = await Run(repo, "Add a method Twice to Calc", "int Twice(int a) => a * 2;", Broken);

            Assert.Equal(1, putBack);
            Assert.Contains("Twice", repo.Read("src/Calc.cs"));
            Assert.Equal(wereThere, System.IO.File.Exists(repo.Path_("tests/CalcTests.cs")));
            if (wereThere) Assert.Equal(Tests, repo.Read("tests/CalcTests.cs"));
            Assert.StartsWith("Added Twice.", answer);
            Assert.Contains("[note] The tests added in tests/CalcTests.cs did not compile.", answer);
            Assert.Contains(observer.Notices, n => n.Contains("put back tests/CalcTests.cs"));
        }

        [Theory]
        [InlineData("Add a method Twice to Calc, and add a test for it", "int Twice(int a) => a * 2;", Broken)] // the tests were asked for
        [InlineData("Add a method Twice to Calc", "Nope Twice(int a) => a * 2;", Broken)] // the feature does not build either
        [InlineData("Add a method Twice to Calc", "int Twice(int a) => a * 2;", "class CalcTests { int _calc; }\n")] // nothing wrong with them
        public async Task Otherwise_they_stay(string request, string code, string test)
        {
            using var repo = new TempRepo();
            repo.Write("tests/CalcTests.cs", Tests);

            var (answer, putBack, _) = await Run(repo, request, code, test);

            Assert.Equal(0, putBack);
            Assert.Equal(test, repo.Read("tests/CalcTests.cs"));
            Assert.DoesNotContain("did not compile", answer);
        }
    }
}
