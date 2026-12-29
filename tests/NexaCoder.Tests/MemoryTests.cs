using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.ViewModels;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The remember tool's .nexacoder/memory.md, and the hint to write an AGENTS.md.</summary>
    public class MemoryTests
    {
        [Fact]
        public void Notes_go_one_per_line_into_the_state_folder()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);

            Assert.True(memory.Save("Build with build.ps1 -Vs2019Check;\n  it also runs the tests.", null, out var message));
            Assert.Contains("later sessions", message);
            Assert.True(memory.Save("- Tests use xUnit.", null, out _));
            Assert.True(memory.Save("tests use XUNIT.", null, out message));

            Assert.Equal("Already saved.", message);
            Assert.Equal("- Build with build.ps1 -Vs2019Check; it also runs the tests.\n- Tests use xUnit.\n", repo.Read(".nexacoder/memory.md"));
            Assert.Equal("*\n", repo.Read(".nexacoder/.gitignore"));
            Assert.Equal(2, memory.CountNotes());
            Assert.False(memory.Save("  \n ", null, out _));
            Assert.False(memory.Save(new string('x', ProjectMemory.MaxNoteChars + 1), null, out message));
            Assert.Contains("one fact per note", message);
        }

        [Fact]
        public void Replaces_changes_the_one_note_it_names()
        {
            using var repo = new TempRepo();
            repo.Write(".nexacoder/memory.md", "Notes from earlier:\r\n- Build with msbuild.\r\n- Build output goes to bin/x64.\r\n");
            var memory = new ProjectMemory(repo.Root);

            Assert.False(memory.Save("Build with build.ps1.", "Build", out var message));
            Assert.Contains("2 notes contain", message);
            Assert.False(memory.Save("Build with build.ps1.", "gradle", out message));
            Assert.Contains("No saved note contains \"gradle\"", message);
            Assert.Contains("- Build output goes to bin/x64.", message);
            Assert.True(memory.Save("Build with build.ps1.", "- build with MSBUILD", out _));

            Assert.Equal("Notes from earlier:\r\n- Build with build.ps1.\r\n- Build output goes to bin/x64.\r\n", repo.Read(".nexacoder/memory.md"));
        }

        [Fact]
        public void A_full_memory_asks_the_model_to_replace_a_note()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            int saved = 0;
            while (memory.Save($"Fact number {saved:D3}: " + new string('x', 200), null, out _)) saved++;

            Assert.True(saved >= 10, saved.ToString());
            Assert.True(new FileInfo(memory.FilePath).Length <= ProjectMemory.MaxChars);
            var another = "Another fact: " + new string('y', 200);
            Assert.False(memory.Save(another, null, out var message));
            Assert.Contains("Memory is full", message);
            Assert.True(memory.Save(another, "Fact number 000", out _));
            Assert.StartsWith("- " + another + "\n- Fact number 001", repo.Read(".nexacoder/memory.md"));
            Assert.True(memory.Clear());
            Assert.False(memory.Clear());
            Assert.Equal("", memory.Read());
        }

        [Fact]
        public void The_prompt_takes_the_memory_once_and_puts_it_last()
        {
            using var repo = new TempRepo();
            repo.Write("AGENTS.md", "Use xUnit.");
            var memory = new ProjectMemory(repo.Root);
            memory.Save("The tests need the Shop database; run setup-db.ps1 first.", null, out _);
            var builder = new SystemPromptBuilder(repo.Root, new NexaConfig(), "# Project\n", null, new ProjectInstructions(repo.Root, null, memory: memory));

            var prompt = builder.Build(AgentMode.Build, Array.Empty<ToolDefinition>());
            memory.Save("Saved during the session.", null, out _);

            int agents = prompt.IndexOf("# Project instructions (AGENTS.md)\nUse xUnit.", StringComparison.Ordinal);
            int notes = prompt.IndexOf("- The tests need the Shop database; run setup-db.ps1 first.", StringComparison.Ordinal);
            Assert.True(agents >= 0 && agents < prompt.IndexOf("# Memory (.nexacoder/memory.md)", StringComparison.Ordinal) && notes > agents, prompt);
            Assert.Same(prompt, builder.Build(AgentMode.Build, Array.Empty<ToolDefinition>()));
            Assert.DoesNotContain("# Memory", new ProjectInstructions(repo.Root).Text);
        }

        [Fact]
        public void Instruction_consumers_do_not_read_a_stale_memory_snapshot()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            Assert.True(memory.Save("Use the old audit receipt.", null, out _));
            var instructions = new ProjectInstructions(repo.Root, memory: memory);
            Assert.Contains("old audit receipt", instructions.Text);
            Assert.True(memory.Save("Use the current audit receipt.", "old audit receipt", out _));
            Assert.Contains("current audit receipt", instructions.Text);
            Assert.DoesNotContain("old audit receipt", instructions.Text);
        }
        [Fact]
        public void Tiny_context_receives_an_old_relevant_fact_not_the_full_local_memory()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            string filler = string.Join("\n", Enumerable.Range(0, 70).Select(i => $"- Example{i:D2}: " + new string('x', 100)));
            repo.Write(".nexacoder/memory.md", "- LedgerVoucher needs the audit receipt.\n" + filler + "\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 2048;
            var builder = new SystemPromptBuilder(repo.Root, config, "", null, new ProjectInstructions(repo.Root, memory: memory));
            builder.RequestMemory("LedgerVoucher");
            var prompt = builder.Build(AgentMode.Build, Array.Empty<ToolDefinition>());
            Assert.Contains("LedgerVoucher needs the audit receipt.", prompt);
            int start = prompt.IndexOf("# Memory (", StringComparison.Ordinal);
            Assert.True(start >= 0 && prompt.Length - start <= 1400);
        }

        [Theory]
        [InlineData("출하검사에서는 뭘 봐야 해?")]
        [InlineData("출하검사를 고쳐 줘")]
        [InlineData("LedgerVoucher를 고쳐 줘")]
        public void A_note_is_found_when_the_word_has_a_particle(string request)
        {
            using var repo = new TempRepo();
            string filler = string.Join("\n", Enumerable.Range(0, 70).Select(i => $"- Example{i:D2}: " + new string('x', 100)));
            repo.Write(".nexacoder/memory.md", "- 출하검사: LedgerVoucher needs the audit receipt.\n" + filler + "\n");
            Assert.StartsWith("- 출하검사", new ProjectMemory(repo.Root).Select(request, 1000));
        }

        [Fact]
        public void A_busy_memory_writer_cannot_lose_an_existing_note()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            Assert.True(memory.Save("Original fact.", null, out _));
            using (var held = new FileStream(repo.Path_(".nexacoder/memory.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(memory.Save("Concurrent fact.", null, out var message));
                Assert.Contains("Memory", message);
                Assert.Equal("- Original fact.", memory.Read());
                Assert.False(memory.Clear());
            }
            Assert.True(memory.Save("Concurrent fact.", null, out _));
            Assert.Equal("- Original fact.\n- Concurrent fact.", memory.Read());
        }

        [Fact]
        public void A_locked_destination_keeps_the_prior_memory_and_reports_failure()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            Assert.True(memory.Save("Original fact.", null, out _));
            using (var held = new FileStream(memory.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(memory.Save("New fact.", null, out var message));
                Assert.Contains("Memory", message);
                Assert.Equal("- Original fact.", memory.Read());
            }
            Assert.True(memory.Save("New fact.", null, out _));
            Assert.Equal("- Original fact.\n- New fact.", memory.Read());
        }
        [Fact]
        public void Local_memory_can_store_more_than_one_prompt_budget()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            for (int i = 0; i < 30; i++) Assert.True(memory.Save($"Fact {i:D2}: " + new string('x', 170), null, out var message), message);
            Assert.Equal(30, memory.CountNotes());
            Assert.True(memory.Read().Length > 4000);
        }

        [Fact]
        public async Task Each_request_recalls_relevant_current_notes_without_expanding_the_prompt()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            string filler = string.Join("\n", Enumerable.Range(0, 65).Select(i => $"- Example{i:D2}: " + new string('x', 100)));
            repo.Write(".nexacoder/memory.md", filler + "\n- LedgerVoucher uses the old receipt policy.\n- 출하검사 설비 상태는 대기 중입니다.\n");
            var instructions = new ProjectInstructions(repo.Root, null, memory: memory);
            var context = repo.Context();
            var llm = new ScriptedLlm().ThenAnswer("Answer one.").ThenAnswer("Answer two.");
            var builder = new SystemPromptBuilder(repo.Root, context.Config, "", null, instructions);
            var agent = new CodingAgent(llm, StandardTools.Create(), context, builder);
            await agent.RunAsync("Recall the LedgerVoucher policy.", NullAgentObserver.Instance, CancellationToken.None);
            string first = llm.Requests[0].Messages.First(m => m.Role == Roles.System).Content!;
            Assert.Contains("LedgerVoucher uses the old receipt policy.", first);
            Assert.DoesNotContain("Example00:", first);
            // Simulate a user correction in the same repository during the session.
            repo.Write(".nexacoder/memory.md", filler + "\n- LedgerVoucher uses the new audit policy.\n- 출하검사 설비 상태는 대기 중입니다.\n");
            await agent.RunAsync("Recall LedgerVoucher and 출하검사 now.", NullAgentObserver.Instance, CancellationToken.None);
            string second = llm.Requests.Last().Messages.First(m => m.Role == Roles.System).Content!;
            Assert.Contains("LedgerVoucher uses the new audit policy.", second);
            Assert.Contains("출하검사 설비 상태는 대기 중입니다.", second);
            Assert.DoesNotContain("LedgerVoucher uses the old receipt policy.", second);
            Assert.DoesNotContain("Example00:", second);
            int memoryStart = second.IndexOf("# Memory (", StringComparison.Ordinal);
            Assert.True(memoryStart >= 0 && second.Length - memoryStart <= 4500);
        }
        [Fact]
        public async Task The_model_saves_a_note_in_plan_mode_without_approval()
        {
            using var repo = new TempRepo();
            var memory = new ProjectMemory(repo.Root);
            var tools = StandardTools.Create().Add(new RememberTool(memory));
            var llm = new ScriptedLlm()
                .ThenCall("save_memory", new { note = "Run the tests with vstest, not dotnet test." })
                .ThenAnswer("Noted.");
            var context = repo.Context(autoApprove: false);
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, context.Config, "# Project\n"));
            agent.Session.Mode = AgentMode.Plan;

            await agent.RunAsync("Remember how to run the tests.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains(llm.Requests[0].Tools, t => t.Name == "remember");
            Assert.Equal("- Run the tests with vstest, not dotnet test.\n", File.ReadAllText(memory.FilePath));
            Assert.Contains("later sessions", llm.Requests[1].Messages.Last(m => m.Role == Roles.Tool).Content);
        }

        [Fact]
        public void The_app_offers_the_tool_when_memory_is_on_and_knows_when_agents_md_is_missing()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.BuildCommand = "build.cmd";

            using (var app = AppHost.Create(repo.Root, config, prompt: null))
            {
                Assert.NotNull(app.Agent.Tools.Find("remember"));
                Assert.False(app.Instructions.HasRepositoryFile);
                Assert.Equal("nothing saved yet", app.Memory.Describe(true));
            }

            repo.Write("CLAUDE.md", "Use xUnit.");
            config.Agent.Memory = false;
            using (var app = AppHost.Create(repo.Root, config, prompt: null))
            {
                Assert.Null(app.Agent.Tools.Find("remember"));
                Assert.True(app.Instructions.HasRepositoryFile);
                Assert.Equal("off (agent.memory)", app.Memory.Describe(false));
            }
        }

        [Fact]
        public void A_notice_button_works_once()
        {
            int runs = 0;
            var feed = new ChatFeed();
            feed.AddNotice("No AGENTS.md.", NoticeLevel.Info, "Write AGENTS.md (/init)", () => runs++);
            feed.AddNotice("Plain.");

            var notice = Assert.IsType<NoticeItem>(feed.Items[0]);
            Assert.Equal("Write AGENTS.md (/init)", notice.ActionText);
            Assert.True(notice.ActionCommand!.CanExecute(null));
            notice.ActionCommand.Execute(null);
            Assert.False(notice.ActionCommand.CanExecute(null));
            Assert.Equal(1, runs);
            Assert.Null(Assert.IsType<NoticeItem>(feed.Items[1]).ActionCommand);
        }
    }
}
