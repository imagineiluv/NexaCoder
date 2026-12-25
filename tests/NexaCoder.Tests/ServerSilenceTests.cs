using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A server that does not answer now and then must not count against the model in "nexacoder eval".</summary>
    public class ServerSilenceTests
    {
        /// <summary>Fails with the given errors first, then answers.</summary>
        sealed class FailingLlm : ILlmClient
        {
            readonly Queue<LlmException> _errors;

            public FailingLlm(params LlmException[] errors) => _errors = new Queue<LlmException>(errors);

            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken) =>
                _errors.Count > 0 ? throw _errors.Dequeue() : Task.FromResult(new ChatResponse { Content = "Done." });
        }

        sealed class SilenceObserver : NullAgentObserver, IServerSilenceObserver
        {
            public List<TimeSpan> Lost { get; } = new();

            public void OnServerSilent(TimeSpan lost) => Lost.Add(lost);
        }

        static async Task<(AgentRunResult Result, SilenceObserver Observer, int Counted)> RunAsync(params LlmException[] errors)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var agent = new CodingAgent(new FailingLlm(errors), new ToolRegistry().Add(new ReadTool()), context, new SystemPromptBuilder(repo.Root, config, ""));
            var observer = new SilenceObserver();
            var result = await agent.RunAsync("go", observer, CancellationToken.None);
            return (result, observer, context.Stats[AgentStats.ServerSilent]);
        }

        [Fact]
        public async Task The_time_without_an_answer_is_told_with_the_pause_before_the_next_try()
        {
            var (result, observer, counted) = await RunAsync(new LlmException("The LLM server sent nothing for 90s."));

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.False(result.ServerFailed);
            Assert.Equal(1, counted);
            Assert.InRange(Assert.Single(observer.Lost).TotalSeconds, 2, 4);
        }

        [Fact]
        public async Task A_request_that_ends_because_the_server_is_silent_says_so()
        {
            var silent = new LlmException("The LLM server sent nothing for 90s.");
            var (result, observer, counted) = await RunAsync(silent, silent, silent);

            Assert.Equal(AgentStopReason.Error, result.Reason);
            Assert.True(result.ServerFailed);
            Assert.False(result.Refused);
            Assert.Equal(3, counted);
            Assert.Equal(3, observer.Lost.Count);
        }

        [Theory]
        [InlineData(400, false)] // the request is wrong: that is a result
        [InlineData(402, true)]
        public async Task Other_errors_are_not_silence(int status, bool refused)
        {
            var (result, observer, counted) = await RunAsync(new LlmException("HTTP " + status, status));

            Assert.False(result.ServerFailed);
            Assert.Equal(refused, result.Refused);
            Assert.Equal(0, counted);
            Assert.Empty(observer.Lost);
        }

        [Theory]
        [InlineData(15, 0, 15)]
        [InlineData(15, 4, 19)]
        [InlineData(15, 40, 30)] // at most the limit once more: a dead server does not keep the evaluation
        public void Time_without_an_answer_is_added_to_the_limit(double limit, double silent, double expected) =>
            Assert.Equal(TimeSpan.FromMinutes(expected), EvalClock.Limit(TimeSpan.FromMinutes(limit), TimeSpan.FromMinutes(silent)));

        [Fact]
        public async Task The_clock_stops_later_when_time_is_given_back()
        {
            // Only "not before" is checked: a busy PC may be late, but never early.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var clock = new EvalClock(TimeSpan.FromSeconds(1));
            clock.GiveBack(TimeSpan.FromSeconds(0.9));
            Assert.Equal(0.9, clock.Silent.TotalSeconds, 3);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(60000, clock.Token));
            Assert.InRange(watch.Elapsed.TotalSeconds, 1.8, 30);
            clock.GiveBack(TimeSpan.FromSeconds(5)); // too late: it stays stopped
            Assert.True(clock.Token.IsCancellationRequested);
        }

        [Theory]
        [InlineData("pass", "pass", 1)]
        [InlineData("fail", "fail", 1)] // a failure of the model is not tried again
        [InlineData("none", null, 1)]   // no more requests: nothing to try
        [InlineData("silent pass", "pass", 2)]
        [InlineData("silent fail", "fail", 2)]
        [InlineData("silent none", null, 2)]
        [InlineData("silent silent", null, 2)]
        public async Task A_run_cut_off_by_the_server_is_made_once_more(string runs, string? expected, int made)
        {
            var next = new Queue<string>(runs.Split(' '));
            int count = 0;
            var result = await EvalRunner.ValidRunAsync(() =>
            {
                count++;
                var run = next.Dequeue();
                return Task.FromResult(run == "none" ? null : new EvalRunner.RunResult { Pass = run == "pass", ServerFailed = run == "silent" });
            }, _ => { });

            Assert.Equal(expected, result is null ? null : result.Pass ? "pass" : "fail");
            Assert.Equal(made, count);
        }
    }
}
