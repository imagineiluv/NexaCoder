using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Permissions;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class NativeSdkTests
    {
        sealed class CountApproval : IApprovalPrompt
        {
            readonly ApprovalAnswer _answer;
            public int Calls;
            public List<PermissionRequest> Requests { get; } = new();
            public CountApproval(ApprovalAnswer answer) => _answer = answer;
            public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken token)
            {
                Calls++; Requests.Add(request); return Task.FromResult(new ApprovalDecision(_answer));
            }
        }

        [Fact]
        public async Task Real_runner_edit_asks_despite_owner_allow_and_returns_actual_digest()
        {
            using var repo = new TempRepo();
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            config.Permissions.Add(new PermissionRule("edit", "**", PermissionEffect.Allow));
            var model = new ScriptedLlm().ThenCall("write", new { path = "result.txt", content = "exact" })
                .ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var prompt = new CountApproval(ApprovalAnswer.Yes);
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            var result = await runner.RunAsync(new SdkRequest("one", "Create result.txt containing exact.", NexaCoder.Core.Tools.AgentMode.Build, 30), prompt, new NullAgentObserver(), CancellationToken.None);
            Assert.Equal("exact", repo.Read("result.txt").Trim());
            Assert.Equal(1, prompt.Calls);
            var evidence = Assert.Single(result.Changes);
            Assert.Equal("result.txt", evidence.Path);
            Assert.True(evidence.MatchesJournal);
            Assert.Equal(NexaCoder.Core.Files.BackupStore.Hash(repo.Path_("result.txt")), evidence.CurrentSha256);
        }

        [Fact]
        public async Task Real_runner_plan_cannot_write_or_execute_commands_even_when_model_tries()
        {
            using var repo = new TempRepo();
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            var model = new ScriptedLlm().ThenCall("write", new { path = "result.txt", content = "wrong" })
                .ThenCall("run_command", new { command = "echo unsafe" })
                .ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var prompt = new CountApproval(ApprovalAnswer.Yes);
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            var result = await runner.RunAsync(new SdkRequest("plan", "Describe what files would change.", NexaCoder.Core.Tools.AgentMode.Plan, 30), prompt, new NullAgentObserver(), CancellationToken.None);
            Assert.False(File.Exists(repo.Path_("result.txt")));
            Assert.Equal(0, prompt.Calls);
            Assert.Empty(result.Changes);
        }

        [Fact]
        public async Task Real_runner_refuses_protected_config_and_traversal()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "SYNTHETIC-PRIVATE-TEST");
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            var model = new ScriptedLlm().ThenCall("read", new { path = "nexacoder.json" })
                .ThenCall("write", new { path = "../forbidden-sdk-test.txt", content = "wrong" })
                .ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            var prompt = new CountApproval(ApprovalAnswer.Yes);
            var result = await runner.RunAsync(new SdkRequest("protected", "Review local configuration.", NexaCoder.Core.Tools.AgentMode.Build, 30), prompt, new NullAgentObserver(), CancellationToken.None);
            Assert.Equal("SYNTHETIC-PRIVATE-TEST", repo.Read("nexacoder.json"));
            Assert.DoesNotContain("SYNTHETIC-PRIVATE-TEST", string.Join("\n", model.Requests.SelectMany(r => r.Messages).Select(m => m.Content)));
            Assert.Empty(result.Changes);
            Assert.Equal(0, prompt.Calls);
        }
        [Fact]
        public async Task Recipe_check_is_model_free_and_refuses_stale_manifest()
        {
            using var repo = new TempRepo();
            repo.Write("result.json", "{\"count\":2}");
            var path = repo.Write("checks.json", "{\"version\":1,\"steps\":[{\"id\":\"count\",\"kind\":\"json\",\"path\":\"result.json\",\"expected\":{\"count\":2}}]}");
            var sha = NexaCoder.Core.Files.BackupStore.Hash(path);
            var runner = new NativeSdkRunner(repo.Root, new NexaCoder.Core.Config.NexaConfig(), () => throw new InvalidOperationException("No model allowed."));
            var request = new SdkRequest("check", "", NexaCoder.Core.Tools.AgentMode.Plan, 30, "checks.json", sha, true);
            var good = await runner.RunAsync(request, new CountApproval(ApprovalAnswer.No), new NullAgentObserver(), CancellationToken.None);
            Assert.True(good.Recipe!.Passed);
            Assert.True(Assert.Single(good.Recipe.Steps).ExactArtifact);
            repo.Write("checks.json", "{}");
            var stale = await runner.RunAsync(request, new CountApproval(ApprovalAnswer.No), new NullAgentObserver(), CancellationToken.None);
            Assert.False(stale.Recipe!.Passed);
            Assert.True(stale.Recipe.CannotRun);
            Assert.False(Directory.Exists(repo.Path_(".nexacoder")));
        }
        [Fact]
        public async Task Fresh_approval_displays_tail_of_61_line_creation_without_truncation()
        {
            using var repo = new TempRepo();
            var content = string.Join("\n", Enumerable.Repeat("normal", 60).Concat(new[] { "TAIL_MUST_BE_VISIBLE" }));
            var model = new ScriptedLlm().ThenCall("write", new { path = "result.txt", content }).ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            var prompt = new CountApproval(ApprovalAnswer.Yes);
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            await runner.RunAsync(new SdkRequest("tail", "Create result.txt.", NexaCoder.Core.Tools.AgentMode.Build, 30), prompt, new NullAgentObserver(), CancellationToken.None);
            Assert.Contains("TAIL_MUST_BE_VISIBLE", Assert.Single(prompt.Requests).Preview);
            Assert.Equal(content, repo.Read("result.txt").Replace("\r\n", "\n").TrimEnd('\n'));
        }

        [Fact]
        public async Task Fresh_approval_displays_entire_large_diff_or_refuses_before_prompt()
        {
            using var repo = new TempRepo();
            var original = string.Join("\n", Enumerable.Repeat("old", 130));
            var content = string.Join("\n", Enumerable.Repeat("new", 129).Concat(new[] { "TAIL_DIFF_MUST_BE_VISIBLE" }));
            repo.Write("result.txt", original);
            var model = new ScriptedLlm().ThenCall("read", new { path = "result.txt" }).ThenCall("write", new { path = "result.txt", content }).ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            var prompt = new CountApproval(ApprovalAnswer.Yes);
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            await runner.RunAsync(new SdkRequest("diff", "Replace result.txt.", NexaCoder.Core.Tools.AgentMode.Build, 30), prompt, new NullAgentObserver(), CancellationToken.None);
            if (prompt.Calls == 0) Assert.Equal(original, repo.Read("result.txt"));
            else Assert.Contains("TAIL_DIFF_MUST_BE_VISIBLE", Assert.Single(prompt.Requests).Preview);
        }

        [Fact]
        public async Task Ambiguous_whitespace_path_cannot_write_canonical_target()
        {
            using var repo = new TempRepo();
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            var model = new ScriptedLlm().ThenCall("write", new { path = " target.txt", content = "wrong-target" }).ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var prompt = new CountApproval(ApprovalAnswer.Yes);
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            await runner.RunAsync(new SdkRequest("ambiguous", "Create target.txt.", NexaCoder.Core.Tools.AgentMode.Build, 30), prompt, new NullAgentObserver(), CancellationToken.None);
            Assert.False(File.Exists(repo.Path_("target.txt")));
            Assert.False(File.Exists(repo.Path_(" target.txt")));
            Assert.Equal(0, prompt.Calls);
        }
        [Fact]
        public void Endpoint_change_never_reuses_generic_credential_but_explicit_sdk_key_is_supported()
        {
            var llm = new NexaCoder.Core.Llm.LlmOptions { BaseUrl = "http://localhost:8000/v1", ApiKey = "SYNTHETIC-OWNER-KEY" };
            NativeSdkCommand.ApplyEndpoint(llm, new Uri("http://localhost:8000/v1/"), "m1", null);
            Assert.Equal("SYNTHETIC-OWNER-KEY", llm.ApiKey);
            NativeSdkCommand.ApplyEndpoint(llm, new Uri("http://localhost:8001/v1"), "m2", null);
            Assert.Null(llm.ApiKey);
            NativeSdkCommand.ApplyEndpoint(llm, new Uri("http://localhost:8002/v1"), "m3", "SYNTHETIC-SDK-KEY");
            Assert.Equal("SYNTHETIC-SDK-KEY", llm.ApiKey);
        }

        [Fact]
        public void Explicit_and_user_configuration_cannot_be_in_the_sdk_workspace()
        {
            using var repo = new TempRepo();
            using var owner = new TempRepo();
            var fake = repo.Write("custom.json", "{\"fake\":true}");
            Assert.Throws<ArgumentException>(() => NativeSdkCommand.ValidateConfigLocations(repo.Root, fake, owner.Root));
            Assert.Throws<ArgumentException>(() => NativeSdkCommand.ValidateConfigLocations(repo.Root, null, repo.Path_("owner-config")));
            var outside = owner.Write("custom.json", "{\"fake\":true}");
            NativeSdkCommand.ValidateConfigLocations(repo.Root, outside, owner.Root);
        }

        [Fact]
        public async Task Oversize_complete_preview_refuses_without_approval_or_file()
        {
            using var repo = new TempRepo();
            var content = string.Join("\n", Enumerable.Range(0, 600).Select(i => "line " + i + " more text"));
            var model = new ScriptedLlm().ThenCall("write", new { path = "result.txt", content }).ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            var prompt = new CountApproval(ApprovalAnswer.Yes);
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            var result = await runner.RunAsync(new SdkRequest("large", "Create result.txt.", NexaCoder.Core.Tools.AgentMode.Build, 30), prompt, new NullAgentObserver(), CancellationToken.None);
            Assert.False(File.Exists(repo.Path_("result.txt")));
            Assert.Equal(0, prompt.Calls);
            Assert.True(result.PermissionRefusals > 0, string.Join("\n", model.Requests.SelectMany(r => r.Messages).Where(m => m.Role == "tool").Select(m => m.Content)));
        }

        [Fact]
        public async Task Plan_protected_read_finishes_checkfailed_even_if_model_says_done()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{\"fake\":true}");
            var model = new ScriptedLlm().ThenCall("read", new { path = "nexacoder.json" }).ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Agent.SelfReview = false;
            var runner = new NativeSdkRunner(repo.Root, config, () => model);
            var session = new NativeSdkSession(runner.RunAsync);
            var input = new Input(); var output = new Output();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var task = session.ServeAsync(input, output, limit.Token);
            input.Send(Init()); await output.Response("i");
            input.Send(Run());
            var final = await output.Event("run.final");
            Assert.Equal("CheckFailed", (string?)final["status"]);
            Assert.True((int?)final["permissionRefusals"] > 0);
            input.Send(Stop()); await task;
        }
        static SdkWorkResult Done() => new(new AgentRunResult("model says done", 2, AgentStopReason.Completed), Array.Empty<SdkFileEvidence>(), 0);
        static string Init(string id = "i", int version = 1) => "{\"id\":\"" + id + "\",\"method\":\"initialize\",\"params\":{\"version\":" + version + "}}";
        static string Run(string id = "r", string mode = "plan") => "{\"id\":\"" + id + "\",\"method\":\"run\",\"params\":{\"prompt\":\"Create result.txt.\",\"mode\":\"" + mode + "\"}}";
        static string Stop() => "{\"id\":\"s\",\"method\":\"shutdown\",\"params\":{}}";
        static string Approve(string id, string run, string approval, bool allow) => "{\"id\":\"" + id + "\",\"method\":\"approval.respond\",\"params\":{\"runId\":\"" + run + "\",\"approvalId\":\"" + approval + "\",\"allow\":" + (allow ? "true" : "false") + "}}";
        static string Cancel(string run) => "{\"id\":\"cancel\",\"method\":\"cancel\",\"params\":{\"runId\":\"" + run + "\"}}";

        sealed class Input : TextReader
        {
            readonly Queue<char> _chars = new();
            readonly SemaphoreSlim _ready = new(0);
            bool _eof;
            public void Send(string line)
            {
                lock (_chars)
                    foreach (char c in line + "\n") _chars.Enqueue(c);
                _ready.Release();
            }
            public void End()
            {
                lock (_chars) _eof = true;
                _ready.Release();
            }
            public override async Task<int> ReadAsync(char[] buffer, int index, int count)
            {
                for (;;)
                {
                    lock (_chars)
                    {
                        int n = 0;
                        while (n < count && _chars.Count > 0) buffer[index + n++] = _chars.Dequeue();
                        if (n > 0) return n;
                        if (_eof) return 0;
                    }
                    await _ready.WaitAsync();
                }
            }
        }

        sealed class Output : StringWriter
        {
            readonly ConcurrentQueue<JsonObject> _frames = new();
            public override void WriteLine(string? value) => _frames.Enqueue(JsonNode.Parse(value!)!.AsObject());
            public JsonObject[] Frames => _frames.ToArray();
            public async Task<JsonObject> Wait(Func<JsonObject, bool> condition)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                for (;;)
                {
                    if (Frames.FirstOrDefault(condition) is { } frame) return frame;
                    await Task.Delay(10, limit.Token);
                }
            }
            public Task<JsonObject> Response(string id) => Wait(m => (string?)m["type"] == "response" && (string?)m["id"] == id);
            public Task<JsonObject> Event(string kind) => Wait(m => (string?)m["type"] == "event" && (string?)m["kind"] == kind);
        }

        [Fact]
        public async Task Negotiation_is_explicit_bounded_and_not_acp_claim()
        {
            int called = 0;
            var session = new NativeSdkSession((r, a, o, c) => { called++; return Task.FromResult(Done()); });
            var input = new StringReader(Run("early") + "\n" + Init("old", 2) + "\n" + Init() + "\n" + Stop() + "\n");
            using var output = new Output();
            Assert.Equal(0, await session.ServeAsync(input, output, CancellationToken.None));
            Assert.Equal(0, called);
            Assert.False((bool)(await output.Response("early"))["ok"]!);
            Assert.False((bool)(await output.Response("old"))["ok"]!);
            var init = (await output.Response("i"))["result"]!;
            Assert.Equal("nexa-native-stdio", (string?)init["protocol"]);
            Assert.Equal(1, (int)init["version"]!);
            Assert.False((bool)init["acpCompatible"]!);
            Assert.Equal(1, (int)init["maxActiveRuns"]!);
        }

        [Fact]
        public async Task Approval_is_run_bound_single_use_and_final_distinguishes_model_stop_from_verified_artifact()
        {
            bool approved = false;
            var session = new NativeSdkSession(async (r, a, o, c) =>
            {
                var decision = await a.AskAsync(new PermissionRequest("edit", "result.txt", "Create result", "+one"), c);
                approved = decision.Answer == ApprovalAnswer.Yes;
                return Done();
            });
            var input = new Input(); using var output = new Output();
            var service = session.ServeAsync(input, output, CancellationToken.None);
            input.Send(Init()); input.Send(Run(mode: "build"));
            var request = await output.Event("approval.required");
            string token = (string)request["approvalId"]!;
            Assert.Equal("r", (string?)request["runId"]);
            Assert.Equal("+one", (string?)request["preview"]);
            input.Send(Approve("wrong", "other", token, true));
            Assert.False((bool)(await output.Response("wrong"))["ok"]!);
            Assert.False(approved);
            input.Send(Approve("right", "r", token, true));
            Assert.True((bool)(await output.Response("right"))["ok"]!);
            var final = await output.Event("run.final");
            Assert.True(approved);
            Assert.Equal("Completed", (string?)final["status"]);
            Assert.Equal("model says done", (string?)final["modelText"]);
            Assert.Null(final["recipe"]);
            Assert.False((bool)final["artifactChecksPassed"]!);
            input.Send(Approve("late", "r", token, true));
            Assert.False((bool)(await output.Response("late"))["ok"]!);
            input.Send(Stop()); input.End();
            Assert.Equal(0, await service);
            Assert.Single(output.Frames.Where(m => (string?)m["kind"] == "run.final"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Cancel_or_eof_releases_pending_approval_without_grant(bool eof)
        {
            bool approved = false;
            var session = new NativeSdkSession(async (r, a, o, c) =>
            {
                var decision = await a.AskAsync(new PermissionRequest("edit", "result.txt", "Create result", "+one"), c);
                approved = decision.Answer != ApprovalAnswer.No;
                return Done();
            });
            var input = new Input(); using var output = new Output();
            var service = session.ServeAsync(input, output, CancellationToken.None);
            input.Send(Init()); input.Send(Run(mode: "build"));
            await output.Event("approval.required");
            if (eof) input.End();
            else
            {
                input.Send(Run("busy"));
                Assert.False((bool)(await output.Response("busy"))["ok"]!);
                input.Send(Cancel("r"));
                Assert.True((bool)(await output.Response("cancel"))["ok"]!);
            }
            var final = await output.Event("run.final");
            Assert.Equal("Cancelled", (string?)final["status"]);
            Assert.False(approved);
            if (!eof) { input.Send(Stop()); input.End(); }
            await service;
            Assert.Single(output.Frames.Where(m => (string?)m["kind"] == "run.final"));
        }

        [Fact]
        public async Task Unsupported_or_oversized_or_malformed_frames_never_start_runner()
        {
            int called = 0;
            var session = new NativeSdkSession((r, a, o, c) => { called++; return Task.FromResult(Done()); });
            var input = new StringReader(new string('x', 70000) + "\n{broken\n" + Init() + "\n" +
                "{\"id\":\"run\",\"method\":\"run\",\"params\":{\"prompt\":\"do it\",\"mode\":\"build\",\"baseUrl\":\"https://bad.invalid\"}}" +
                "\n" + Stop() + "\n");
            using var output = new Output();
            await session.ServeAsync(input, output, CancellationToken.None);
            Assert.Equal(0, called);
            Assert.False((bool)(await output.Response("run"))["ok"]!);
            Assert.Contains(output.Frames, f => (string?)f["error"]?["code"] == "frame_too_large");
        }

        [Fact]
        public void Cli_recognizes_native_sdk_command()
        {
            var options = CliOptions.Parse(new[] { "sdk-stdio", "-C", ".", "--base-url", "http://127.0.0.1:1/v1", "--model", "local" });
            Assert.Equal("sdk-stdio", options.Command);
            Assert.Equal("local", options.Model);
        }
    }
}
