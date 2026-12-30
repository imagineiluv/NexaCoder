using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Under a summary in the middle of a request it says whether the changed files compile: the summary keeps errors that are solved.</summary>
    public class CompileStateTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        static CompiledFile Good(string file, params string[] codes) => new(file, true, null, codes);

        static CompiledFile Bad(string file, string errors) => new(file, false, errors, Array.Empty<string>());

        static CompiledFile Unknown(string file) => new(file, false, null, Array.Empty<string>());

        const string Yes = "Whether the changed C# files compile, checked just now:\n- A.cs: yes, without an error";

        [Fact]
        public void Errors_of_the_summary_that_are_solved_are_named()
        {
            var text = CompileState.Describe("Build fails with CS0111 (duplicate members) and CS1061. Fix CS0111.", new[] { Good("A.cs"), Good("B.cs") }, out var solved);
            Assert.True(solved);
            Assert.Equal(Yes + "\n- B.cs: yes, without an error\nNone of these files has CS0111 or CS1061 now, whatever the summary says: do not look for them there. Go on with what the request still needs.", text);
        }

        [Fact]
        public void One_that_is_there_as_a_warning_is_not()
        {
            Assert.Equal(Yes, CompileState.Describe("CS8602 is left.", new[] { Good("A.cs", "CS8602") }, out var solved));
            Assert.False(solved);
        }

        [Fact]
        public void A_summary_without_errors_gets_only_the_state()
        {
            Assert.Equal(Yes, CompileState.Describe("All is well.", new[] { Good("A.cs") }, out var solved));
            Assert.False(solved);
        }

        [Fact]
        public void Errors_that_are_there_are_shown_and_nothing_is_called_solved()
        {
            var text = CompileState.Describe("CS0111", new[] { Good("A.cs"), Bad("B.cs", "  line 3: CS0103 The name 'id' does not exist in the current context") }, out var solved);
            Assert.False(solved);
            Assert.Equal(Yes + "\n- B.cs: no\n  line 3: CS0103 The name 'id' does not exist in the current context", text);
        }

        [Fact]
        public void What_cannot_be_told_is_left_out()
        {
            Assert.Equal(Yes, CompileState.Describe("CS0111", new[] { Good("A.cs"), Unknown("B.cs") }, out var solved));
            Assert.False(solved);
            Assert.Null(CompileState.Describe("CS0111", new[] { Unknown("B.cs") }, out _));
            Assert.Null(CompileState.Describe("CS0111", Array.Empty<CompiledFile>(), out _));
        }

        /// <summary>A second Dispose is taken out, and the summary written after that still speaks of it.</summary>
        [Theory]
        [InlineData("", true)]
        [InlineData("    int Wrong() => missing;\n", false)]
        public async Task A_summary_in_the_middle_of_a_request_says_it(string left, bool solved)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            repo.Write("Shop/A.cs", "partial class A\n{\n    void Close() { }\n}\n");
            repo.Write("Shop/B.cs", "partial class A\n{\n    void Close() { }\n}\n");
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Llm.ContextWindow = 6_000;
            config.Llm.MaxOutputTokens = 500;
            config.Agent.Compaction = "summary";
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "Shop/B.cs" })
                .ThenCall("edit", new { path = "Shop/B.cs", old_string = "    void Close() { }\n", new_string = left + "    void Open() { }\n" });
            for (int i = 0; i < 36; i++) // the text of one of them is taken for the summary
            {
                repo.Write($"F{i}.txt", "nothing\n");
                llm.Then(new ChatResponse { Content = $"Part {i}: the build fails with CS0111. " + string.Join(" ", Enumerable.Range(i * 100, 100)), ToolCalls = new[] { new ToolCall("p" + i, "read", $"{{\"path\":\"F{i}.txt\"}}") } });
            }

            for (int i = 0; i < 12; i++) llm.ThenAnswer("Close is there once.");
            var session = new AgentSession();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool(Check)), context, new SystemPromptBuilder(repo.Root, config, ""), session)
            {
                CheckCompiles = (files, token) => Check.CompileStatesAsync(context, files, token),
            };
            await agent.RunAsync("Shop/B.cs: replace the second Close with Open.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.True(session.Summaries > 0);
            var summary = llm.Requests.SelectMany(r => r.Messages).First(m => m.Kind == MessageKind.Summary).Content!;
            Assert.Contains("Whether the changed C# files compile, checked just now:\n- Shop/B.cs: " + (solved ? "yes, without an error\nNone of these files has CS0111 now" : "no\n  line 3: CS0103 "), summary);
            Assert.Equal(solved, context.Stats[AgentStats.SummarySolved] > 0);
        }
    }
}
