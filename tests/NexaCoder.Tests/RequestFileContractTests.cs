using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class RequestFileContractTests
    {
        static CodingAgent Agent(TempRepo repo, ScriptedLlm llm)
        {
            var config = new NexaConfig();
            config.Llm.Model = "glm-5.2";
            config.Agent.SelfReview = false;
            config.Agent.EditVotes = 1;
            config.Build.Verify = "off";
            return new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool()),
                repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
        }

        [Theory]
        [InlineData("Read reference.txt and create result.txt.")]
        [InlineData("reference.txt 파일 참고해서 result.txt 파일 만들어줘!")]
        public async Task A_model_cannot_claim_a_file_task_done_without_its_requested_evidence(string request)
        {
            using var repo = new TempRepo();
            repo.Write("reference.txt", "ALLOWED=42\n");
            var llm = new ScriptedLlm().ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var agent = Agent(repo, llm);
            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.False(File.Exists(repo.Path_("result.txt")));
            Assert.Contains("result.txt", result.FinalText);
            Assert.Contains(llm.Requests.Skip(1).SelectMany(r => r.Messages), m => (m.Content ?? "").Contains("reference.txt") && (m.Content ?? "").Contains("result.txt"));
        }

        [Fact]
        public async Task Reference_read_and_an_actual_new_file_satisfy_the_contract_without_extra_round()
        {
            using var repo = new TempRepo();
            repo.Write("reference.txt", "ALLOWED=42\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "reference.txt" })
                .ThenCall("write", new { path = "result.txt", content = "ALLOWED=42\n" }).ThenAnswer("Done.");
            var agent = Agent(repo, llm);
            var result = await agent.RunAsync("reference.txt를 읽고 result.txt를 생성해줘.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("ALLOWED=42\n", repo.Read("result.txt"));
            Assert.Equal("ALLOWED=42\n", repo.Read("reference.txt"));
            Assert.Equal(3, llm.Requests.Count);
        }

        [Fact]
        public async Task Source_is_never_an_edit_target_and_target_waits_for_source()
        {
            using var repo = new TempRepo();
            repo.Write("reference.txt", "old=42\n");
            repo.Write("result.txt", "old=1\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "result.txt" })
                .ThenCall("edit", new { path = "result.txt", old_string = "old=1", new_string = "old=99" })
                .ThenCall("read", new { path = "reference.txt" })
                .ThenCall("edit", new { path = "reference.txt", old_string = "old=42", new_string = "old=99" })
                .ThenCall("edit", new { path = "result.txt", old_string = "old=1", new_string = "old=42" })
                .ThenAnswer("Done.");
            var agent = Agent(repo, llm);
            var result = await agent.RunAsync("Read reference.txt and edit result.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("old=42\n", repo.Read("reference.txt"));
            Assert.Equal("old=42\n", repo.Read("result.txt"));
            var errors = agent.Session.History.Where(m => m.Role == "tool").Select(m => m.Content ?? "").Where(s => s.StartsWith("ERROR")).ToList();
            Assert.Contains(errors, x => x.Contains("reference.txt") && x.Contains("read"));
            Assert.Contains(errors, x => x.Contains("reference.txt") && x.Contains("read-only"));
        }

        [Fact]
        public async Task Wrong_file_or_net_zero_does_not_satisfy_an_explicit_target()
        {
            using var repo = new TempRepo();
            repo.Write("target.txt", "value=1\n");
            repo.Write("other.txt", "value=2\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "target.txt" })
                .ThenCall("edit", new { path = "target.txt", old_string = "value=1", new_string = "value=3" })
                .ThenCall("edit", new { path = "target.txt", old_string = "value=3", new_string = "value=1" })
                .ThenAnswer("Done.").ThenAnswer("Done.");
            var result = await Agent(repo, llm).RunAsync("Edit target.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.Equal("value=1\n", repo.Read("target.txt"));
            Assert.Equal("value=2\n", repo.Read("other.txt"));
        }

        [Fact]
        public void Glm_guided_code_evidence_is_automatic_without_hiding_full_tools_and_can_be_disabled()
        {
            var config = new NexaConfig();
            config.Llm.Model = "glm-5.2";
            config.Agent.Profile = "full";
            Assert.Equal("full", ModelProfile.For(config).Name);
            Assert.True(NextStep.IsOn(config));
            Assert.True(NexaCoder.Tools.CSharp.ConnectedCode.IsOn(config));
            config.Agent.NextStepHints = "off";
            config.Agent.ConnectedCode = "off";
            Assert.False(NextStep.IsOn(config));
            Assert.False(NexaCoder.Tools.CSharp.ConnectedCode.IsOn(config));
        }

        [Fact]
        public async Task Explicit_multiple_targets_must_all_have_a_net_change()
        {
            using var repo = new TempRepo();
            repo.Write("first.txt", "value=1\n"); repo.Write("second.txt", "value=1\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "first.txt" })
                .ThenCall("edit", new { path = "first.txt", old_string = "value=1", new_string = "value=2" })
                .ThenAnswer("Done.").ThenAnswer("Done.");
            var result = await Agent(repo, llm).RunAsync("Edit first.txt and second.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.Contains("second.txt", result.FinalText);
            Assert.Equal("value=1\n", repo.Read("second.txt"));
        }

        [Fact]
        public async Task Ambiguous_bare_target_is_not_guessed()
        {
            using var repo = new TempRepo();
            repo.Write("left/target.txt", "value=1\n"); repo.Write("right/target.txt", "value=1\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "left/target.txt" })
                .ThenCall("edit", new { path = "left/target.txt", old_string = "value=1", new_string = "value=2" })
                .ThenAnswer("Done.").ThenAnswer("Done.");
            var result = await Agent(repo, llm).RunAsync("Edit target.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.Equal("value=1\n", repo.Read("left/target.txt"));
            Assert.Equal("value=1\n", repo.Read("right/target.txt"));
        }
        [Fact]
        public async Task Create_is_not_permission_to_overwrite_an_existing_named_file()
        {
            using var repo = new TempRepo(); repo.Write("result.txt", "preserve\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "result.txt" })
                .ThenCall("write", new { path = "result.txt", content = "replacement\n" })
                .ThenAnswer("Done.").ThenAnswer("Done.");
            var result = await Agent(repo, llm).RunAsync("Create result.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.Equal("preserve\n", repo.Read("result.txt"));
        }

        [Fact]
        public async Task Edit_is_not_permission_to_create_a_missing_named_file()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenCall("write", new { path = "missing.txt", content = "unexpected\n" })
                .ThenAnswer("Done.").ThenAnswer("Done.");
            var result = await Agent(repo, llm).RunAsync("Edit missing.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.False(File.Exists(repo.Path_("missing.txt")));
        }
        [Fact]
        public async Task Do_not_invent_a_write_in_a_question_or_negated_request()
        {
            using var repo = new TempRepo(); repo.Write("target.txt", "value=1\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "target.txt" }).ThenAnswer("value=1");
            var result = await Agent(repo, llm).RunAsync("Read target.txt. Do not edit target.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("value=1\n", repo.Read("target.txt"));
        }
    }
}