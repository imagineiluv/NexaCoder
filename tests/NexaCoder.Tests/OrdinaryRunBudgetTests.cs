using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using Xunit;

namespace NexaCoder.Tests
{
    public class OrdinaryRunBudgetTests
    {
        [Fact]
        public async Task One_deadline_cancels_a_wait_and_does_not_restart_for_retry()
        {
            using var run = new OrdinaryRunBudget(TimeSpan.FromMilliseconds(150), CancellationToken.None);
            var started = new List<CancellationToken>();
            var timeout = await Assert.ThrowsAsync<OrdinaryRunTimeoutException>(() => run.RunAsync(async ct =>
            {
                started.Add(ct);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { started.Add(ct); }
                // A retry must receive the same already-cancelled budget token.
                await Task.Delay(Timeout.Infinite, ct);
                return 1;
            }));
            Assert.Equal(2, started.Count);
            Assert.Equal(started[0], started[1]);
            Assert.True(started[1].IsCancellationRequested);
            Assert.Contains("incomplete", timeout.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task An_expired_run_cannot_report_success_even_if_work_returns()
        {
            using var run = new OrdinaryRunBudget(TimeSpan.FromMilliseconds(150), CancellationToken.None);
            await Assert.ThrowsAsync<OrdinaryRunTimeoutException>(() => run.RunAsync(async ct =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { }
                return "would otherwise look completed";
            }));
        }

        [Fact]
        public async Task Manual_cancellation_is_not_reported_as_a_deadline()
        {
            using var user = new CancellationTokenSource();
            using var run = new OrdinaryRunBudget(TimeSpan.FromMinutes(5), user.Token);
            var work = run.RunAsync(async ct => { await Task.Delay(Timeout.Infinite, ct); return 3; });
            user.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
            Assert.False(run.DeadlineReached);
        }

        [Fact]
        public async Task Default_is_unbounded_and_goal_settings_are_unchanged()
        {
            var settings = new NexaConfig();
            Assert.Equal(0, settings.Agent.RequestTimeoutSeconds);
            Assert.Equal(15, settings.Agent.ProgressIntervalSeconds);
            using var run = new OrdinaryRunBudget(settings.Agent.RequestTimeoutSeconds, CancellationToken.None);
            Assert.False(run.Enabled);
            Assert.Equal(42, await run.RunAsync(ct => Task.FromResult(42)));
            Assert.False(run.DeadlineReached);
        }

        [Fact]
        public void Progress_identifies_phases_without_tool_names_or_content()
        {
            using var run = new OrdinaryRunBudget(180, CancellationToken.None);
            Assert.Contains("Waiting for model", run.ProgressText);
            run.Phase = OrdinaryRunPhase.Reasoning;
            Assert.Contains("Thinking", run.ProgressText);
            run.Phase = OrdinaryRunPhase.Tool;
            Assert.Contains("Running tool", run.ProgressText);
            run.Phase = OrdinaryRunPhase.Approval;
            Assert.Contains("Waiting for approval", run.ProgressText);
            Assert.Contains("180s", run.ProgressText);
        }

        [Fact]
        public void Timed_redirected_approval_fails_closed_without_consuming_input()
        {
            var read = 0;
            var answer = ConsoleUi.ReadTimedApprovalLine(true, CancellationToken.None, () => true,
                () => { read++; throw new InvalidOperationException(); }, _ => {});
            Assert.Null(answer);
            Assert.Equal(0, read);
        }

        [Fact]
        public void Expired_approval_rejects_even_a_ready_yes_key()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var read = 0;
            Assert.ThrowsAny<OperationCanceledException>(() =>
                ConsoleUi.ReadTimedApprovalLine(false, cts.Token, () => true,
                    () => { read++; return new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false); }, _ => {}));
            Assert.Equal(0, read);
        }

        [Fact]
        public void Timed_approval_can_type_and_correct_a_short_answer()
        {
            var keys = new Queue<ConsoleKeyInfo>(new[] {
                new ConsoleKeyInfo('n', ConsoleKey.N, false, false, false),
                new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false),
                new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false),
                new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false) });
            Assert.Equal("y", ConsoleUi.ReadTimedApprovalLine(false, CancellationToken.None, () => keys.Count > 0, keys.Dequeue, _ => {}));
        }
        [Fact]
        public void Settings_admit_an_opt_in_ordinary_request_deadline()
        {
            var config = System.Text.Json.JsonSerializer.Deserialize<NexaConfig>("{\"agent\":{\"requestTimeoutSeconds\":180,\"progressIntervalSeconds\":10}}", NexaConfig.JsonOptions)!;
            var timeout = config.Agent.GetType().GetProperty("RequestTimeoutSeconds");
            Assert.NotNull(timeout);
            Assert.Equal(180, (int)timeout!.GetValue(config.Agent)!);
            var interval = config.Agent.GetType().GetProperty("ProgressIntervalSeconds");
            Assert.NotNull(interval);
            Assert.Equal(10, (int)interval!.GetValue(config.Agent)!);
        }

        sealed class UnavailableModel : NexaCoder.Core.Llm.ILlmClient
        {
            public int Calls { get; private set; }
            public Task<NexaCoder.Core.Llm.ChatResponse> CompleteAsync(NexaCoder.Core.Llm.ChatRequest request,
                NexaCoder.Core.Llm.IStreamObserver? observer, CancellationToken cancellationToken)
            {
                Calls++;
                throw new NexaCoder.Core.Llm.LlmException("temporary model unavailable", 503);
            }
        }

        [Fact]
        public async Task Real_agent_retry_delay_consumes_the_same_request_budget()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            var model = new UnavailableModel();
            var ctx = repo.Context(config: config);
            var agent = new CodingAgent(model, NexaCoder.Tools.StandardTools.Create(), ctx,
                new SystemPromptBuilder(repo.Root, config, ""));
            using var budget = new OrdinaryRunBudget(TimeSpan.FromMilliseconds(1500), CancellationToken.None);
            await Assert.ThrowsAsync<OrdinaryRunTimeoutException>(() =>
                budget.RunAsync(ct => agent.RunAsync("Answer briefly.", NullAgentObserver.Instance, ct)));
            Assert.Equal(1, model.Calls); // client retry delay is 2 seconds and must not restart after the deadline
        }

        [Fact]
        public void Desktop_observer_updates_the_shared_phase_without_an_actual_window()
        {
            using var budget = new OrdinaryRunBudget(180, CancellationToken.None);
            var feed = new NexaCoder.Desktop.ViewModels.ChatFeed();
            var observer = new NexaCoder.Desktop.ViewModels.UiObserver(feed, action => action(), () => null)
            { OrdinaryProgress = budget };
            observer.OnStepStart(1);
            Assert.Equal(OrdinaryRunPhase.WaitingForModel, budget.Phase);
            observer.OnReasoningDelta("thinking");
            Assert.Equal(OrdinaryRunPhase.Reasoning, budget.Phase);
            var call = new NexaCoder.Core.Llm.ToolCall("one", "read", "{}");
            observer.OnToolCall(call, "read");
            Assert.Equal(OrdinaryRunPhase.Tool, budget.Phase);
            observer.OnToolResult(call, NexaCoder.Core.Tools.ToolResult.Ok("done"));
            Assert.Equal(OrdinaryRunPhase.WaitingForModel, budget.Phase);
            observer.OnTextDelta("answer");
            Assert.Equal(OrdinaryRunPhase.Answering, budget.Phase);
        }
    }
}
