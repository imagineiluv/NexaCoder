using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class InstructionTests
    {
        [Fact]
        public void Remember_creates_agents_md_with_a_notes_section()
        {
            using var repo = new TempRepo();
            var instructions = new ProjectInstructions(repo.Root);

            var path = instructions.Remember("Build with build.ps1 -Vs2019Check.", user: false);
            instructions.Remember("- Tests use xUnit\nand run with vstest.", user: false);

            Assert.Equal(repo.Path_("AGENTS.md"), path);
            Assert.Equal("## Notes\n- Build with build.ps1 -Vs2019Check.\n- Tests use xUnit and run with vstest.\n", repo.Read("AGENTS.md"));
        }

        [Fact]
        public void Remember_adds_to_the_end_of_the_notes_section_and_keeps_the_line_endings()
        {
            using var repo = new TempRepo();
            repo.Write("AGENTS.md", "# Shop\r\n\r\n## Notes\r\n- one\r\n\r\n## Layout\r\nsrc: code\r\n");

            ProjectInstructions.AddNote(repo.Path_("AGENTS.md"), "two");

            Assert.Equal("# Shop\r\n\r\n## Notes\r\n- one\r\n- two\r\n\r\n## Layout\r\nsrc: code\r\n", repo.Read("AGENTS.md"));
        }

        [Fact]
        public void Remember_starts_a_notes_section_after_the_existing_text()
        {
            using var repo = new TempRepo();
            repo.Write("AGENTS.md", "# Shop\n\nBuild with msbuild.\n\n\n");

            ProjectInstructions.AddNote(repo.Path_("AGENTS.md"), "C# 9 at most");

            Assert.Equal("# Shop\n\nBuild with msbuild.\n\n## Notes\n- C# 9 at most\n", repo.Read("AGENTS.md"));
            Assert.Throws<ArgumentException>(() => ProjectInstructions.AddNote(repo.Path_("AGENTS.md"), " \n "));
        }

        [Fact]
        public void The_user_flag_picks_the_users_file()
        {
            Assert.Equal(("use tabs", true), ProjectInstructions.ParseRemember(" --user  use tabs"));
            Assert.Equal(("--username is admin", false), ProjectInstructions.ParseRemember("--username is admin"));
            Assert.Equal(("", true), ProjectInstructions.ParseRemember("--USER"));
            Assert.Equal(("reply in Korean", false), ProjectInstructions.ParseRemember("reply in Korean"));

            using var repo = new TempRepo();
            var userFile = repo.Path_("home/.nexacoder/AGENTS.md");
            var instructions = new ProjectInstructions(repo.Root, userFile);
            Assert.Equal(userFile, instructions.Remember("reply in Korean", user: true));
            Assert.Equal("## Notes\n- reply in Korean\n", File.ReadAllText(userFile));
            Assert.False(File.Exists(repo.Path_("AGENTS.md")));
        }

        [Fact]
        public void The_prompt_carries_the_users_file_first_and_follows_changes()
        {
            using var repo = new TempRepo();
            var userFile = repo.Path_("home/AGENTS.md");
            repo.Write("home/AGENTS.md", "Reply in Korean.");
            repo.Write("CLAUDE.md", "Use xUnit.");
            var instructions = new ProjectInstructions(repo.Root, userFile);
            var builder = new SystemPromptBuilder(repo.Root, new NexaConfig(), "# Project\nSolutions: Shop.sln\n", null, instructions);

            var before = builder.Build(AgentMode.Build, Array.Empty<ToolDefinition>());
            Assert.Same(before, builder.Build(AgentMode.Build, Array.Empty<ToolDefinition>()));
            instructions.Remember("Build with build.ps1.", user: false);
            var after = builder.Build(AgentMode.Build, Array.Empty<ToolDefinition>());

            Assert.DoesNotContain("build.ps1", before);
            int user = after.IndexOf("# The user's instructions for every repository (~/.nexacoder/AGENTS.md)\nReply in Korean.", StringComparison.Ordinal);
            int agents = after.IndexOf("# Project instructions (AGENTS.md)\n## Notes\n- Build with build.ps1.", StringComparison.Ordinal);
            int claude = after.IndexOf("# Project instructions (CLAUDE.md)\nUse xUnit.", StringComparison.Ordinal);
            Assert.True(after.IndexOf("Solutions: Shop.sln", StringComparison.Ordinal) < user && user < agents && agents < claude, after);
            Assert.Equal(new[] { userFile, repo.Path_("AGENTS.md"), repo.Path_("CLAUDE.md") }, instructions.ExistingFiles);
        }

        [Fact]
        public async Task An_agents_md_the_agent_writes_is_in_the_next_prompt()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var instructions = new ProjectInstructions(repo.Root);
            var prompt = new SystemPromptBuilder(repo.Root, config, ProjectScanner.BuildProjectMap(repo.Root, context.Walker), null, instructions);
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "AGENTS.md", content = "# Shop\nBuild: msbuild Shop.sln\n" })
                .ThenAnswer("Wrote AGENTS.md.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, prompt);

            await agent.RunAsync(ProjectInstructions.InitRequest, NullAgentObserver.Instance, CancellationToken.None);

            Assert.DoesNotContain("Build: msbuild Shop.sln", llm.Requests[0].Messages[0].Content);
            Assert.Contains("# Project instructions (AGENTS.md)\n# Shop\nBuild: msbuild Shop.sln", llm.Requests[1].Messages[0].Content);
        }
    }
}
