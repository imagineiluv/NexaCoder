using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A small model gets no tools for C# in a folder that has none (agent.csharpTools).</summary>
    public class CodeInReachTests
    {
        static readonly string[] CodeTools = { "build", "find_references", "find_symbol", "rename_symbol", "replace_symbol", "test" };

        static NexaConfig Config(string model = "qwen3-8b", Action<NexaConfig>? change = null)
        {
            var config = new NexaConfig { AutoApprove = true };
            config.Llm.Model = model;
            config.Agent.SelfReview = false;
            change?.Invoke(config);
            return config;
        }

        static CodingAgent Agent(TempRepo repo, ScriptedLlm llm, NexaConfig config)
        {
            var context = repo.Context(config: config);
            var prompt = new SystemPromptBuilder(repo.Root, config, "", Task.FromResult("Build tools: MSBuild.")) { Folders = context.Others, Code = new CodeInReach(context) };
            return new CodingAgent(llm, StandardTools.Create(), context, prompt);
        }

        static List<string> CodeToolsOf(ScriptedLlm llm, int request) =>
            llm.Requests[request].Tools.Select(t => t.Name).Where(CodeTools.Contains).OrderBy(n => n, StringComparer.Ordinal).ToList();

        static string System(ScriptedLlm llm, int request) => llm.Requests[request].Messages[0].Content!;

        [Theory]
        [InlineData("flow.json", "qwen3-8b", "auto", "Describe the flow.", false)]
        [InlineData("flow.json", "qwen3-8b", "on", "Describe the flow.", true)]
        [InlineData("flow.json", "big-model", "auto", "Describe the flow.", true)]
        [InlineData("flow.json", "qwen3-8b", "auto", "C#으로 계산기를 만들어 줘", true)] // the first request of a new program
        [InlineData("src/A.cs", "qwen3-8b", "auto", "Describe the flow.", true)]
        [InlineData("App.vbproj", "qwen3-8b", "auto", "Describe the flow.", true)]
        [InlineData(null, "qwen3-8b", "auto", "Describe the flow.", true)] // an empty folder: anything may come
        public async Task The_tools_for_code_are_offered_where_there_can_be_code(string? file, string model, string setting, string request, bool offered)
        {
            using var repo = new TempRepo();
            if (file is not null) repo.Write(file, "x");
            var llm = new ScriptedLlm().ThenAnswer("It starts at a.");

            await Agent(repo, llm, Config(model, c => c.Agent.CsharpTools = setting)).RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(offered ? CodeTools : Array.Empty<string>(), CodeToolsOf(llm, 0));
            Assert.Contains(llm.Requests[0].Tools, t => t.Name == "edit");
            Assert.Equal(offered, System(llm, 0).Contains("find_symbol"));
            Assert.Equal(offered, System(llm, 0).Contains("Build tools: MSBuild."));
        }

        [Fact]
        public async Task They_come_back_with_the_first_source_file()
        {
            using var repo = new TempRepo();
            repo.Write("notes.md", "x");
            var llm = new ScriptedLlm().ThenCall("write", new { path = "list.txt", content = "a" })
                .ThenCall("write", new { path = "Program.cs", content = "class Program { static void Main() { } }" }).ThenAnswer("Done.").ThenAnswer("Yes.");
            var agent = Agent(repo, llm, Config(change: c => c.Build.Verify = "off"));

            await agent.RunAsync("Make a small program.", NullAgentObserver.Instance, CancellationToken.None);
            await agent.RunAsync("Is it ready?", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Empty(CodeToolsOf(llm, 0));
            Assert.Empty(CodeToolsOf(llm, 1));
            Assert.Equal(CodeTools, CodeToolsOf(llm, 2));
            Assert.Contains("Build tools: MSBuild.", System(llm, 2));
            Assert.Equal(CodeTools, CodeToolsOf(llm, llm.Requests.Count - 1));
        }

        [Fact]
        public void They_come_back_with_an_opened_folder_or_files_made_by_a_command()
        {
            using var repo = new TempRepo();
            repo.Write("work/notes.md", "x");
            repo.Write("other/A.cs", "class A { }");
            var config = Config();
            var context = new ToolContext
            {
                Root = PathUtil.Normalize(repo.Path_("work")), Config = config, Permissions = repo.Context(config: config).Permissions, Tracker = new FileTracker(),
                Backups = new BackupStore(repo.Path_("backups")), Walker = new FileWalker(PathUtil.Normalize(repo.Path_("work"))), Others = new OtherFolders(),
            };
            var code = new CodeInReach(context);

            Assert.True(code.IsMissing(config));
            context.Others.Add(PathUtil.Normalize(repo.Path_("other")));
            Assert.False(code.IsMissing(config));

            code = new CodeInReach(context);
            context.Others.Remove(PathUtil.Normalize(repo.Path_("other")));
            Assert.True(code.IsMissing(config));
            repo.Write("work/New.csproj", "<Project />");
            context.Backups.CurrentTurn++; // looked for once in each request
            Assert.False(code.IsMissing(config));
        }

        [Fact]
        public async Task A_build_or_test_command_of_the_user_stays()
        {
            using var repo = new TempRepo();
            repo.Write("flow.json", "{}");
            var llm = new ScriptedLlm().ThenAnswer("It starts at a.");

            await Agent(repo, llm, Config(change: c => c.Build.BuildCommand = "check.cmd")).RunAsync("Describe the flow.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(new[] { "build" }, CodeToolsOf(llm, 0));
            Assert.Contains("Build tools: MSBuild.", System(llm, 0));
        }

        [Theory]
        [InlineData("Program.cs를 고쳐 줘", true)]
        [InlineData("닷넷 콘솔 프로그램", true)]
        [InlineData("a WPF window", true)]
        [InlineData("make styles.css shorter", false)]
        [InlineData("워크플로우를 하나 만들어 줘", false)]
        public void Requests_about_code_are_known(string request, bool code)
        {
            using var repo = new TempRepo();
            repo.Write("flow.json", "{}");
            var config = Config();
            var reach = new CodeInReach(repo.Context(config: config));
            reach.Request(request);
            Assert.Equal(!code, reach.IsMissing(config));
        }
    }
}
