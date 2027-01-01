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
            public CountApproval(ApprovalAnswer answer) => _answer = answer;
            public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken token)
            {
                Calls++; return Task.FromResult(new ApprovalDecision(_answer));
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
