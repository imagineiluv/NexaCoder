using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A server that says every few seconds that it is working, and then no longer does.</summary>
    public class SignsOfLifeTests
    {
        const int Never = 60_000;
        const string Empty = "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\n\n";
        const string Comment = ": keep-alive\n\n";
        const string End = "data: {\"choices\":[{\"delta\":{\"content\":\"end\"},\"finish_reason\":\"stop\"}]}\n\n";

        static readonly (int, string)[] Working = { (0, Empty), (150, Empty), (150, Empty), (150, Empty) };
        static readonly (int, string)[] Text = Enumerable.Range(0, 3).Select(i => (0, $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"w{i} \"}}}}]}}\n\n")).ToArray();

        static readonly ToolDefinition ReadTool = new("read", "Read a file", Schema.Object(("path", Schema.String("path"), true)));

        static OpenAiChatClient Client(params IEnumerable<(int, string)>[] replies)
        {
            var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 60 }, new Replies(replies.Select(r => r.ToArray()).ToArray())) { LostAfter = TimeSpan.FromSeconds(1) };
            client.Signs.Apart = TimeSpan.FromMilliseconds(50);
            return client;
        }

        static Task<ChatResponse> AskAsync(OpenAiChatClient client) =>
            client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hello") }, Tools = new[] { ReadTool } }, NullStreamObserver.Instance, CancellationToken.None);

        static async Task IsGivenUpSoonAsync(OpenAiChatClient client)
        {
            var watch = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<LlmException>(() => AskAsync(client));
            Assert.Contains("not even the sign that it is working", ex.Message);
            Assert.True(ex.IsTransient);
            Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 30);
        }

        /// <summary>The server had answered after 68 s, nothing of it arrived, and NexaCoder waited for five minutes.</summary>
        [Theory]
        [InlineData(Empty)]
        [InlineData(Comment)]
        public async Task When_the_signs_stop_the_reply_is_given_up_soon(string sign)
        {
            using var client = Client(new[] { (0, Empty), (150, sign), (150, sign), (Never, End) });
            await IsGivenUpSoonAsync(client);
        }

        [Fact]
        public async Task What_one_reply_showed_holds_for_the_next()
        {
            using var client = Client(Working.Append((0, End)), new[] { (Never, End) });
            Assert.Equal("end", (await AskAsync(client)).Content);
            await IsGivenUpSoonAsync(client);
        }

        /// <summary>Were it wrong to give up, it would be so each time, and the request would fail where waiting had helped.</summary>
        [Fact]
        public async Task The_try_after_it_waits_as_long_as_before()
        {
            using var client = Client(Working.Append((Never, End)), Working.Append((2500, End)), Working.Append((Never, End)));
            await IsGivenUpSoonAsync(client);
            Assert.Equal("end", (await AskAsync(client)).Content);
            await IsGivenUpSoonAsync(client);
        }

        /// <summary>A server may be silent while it holds a tool call back, though it gives signs while it reads the prompt.</summary>
        [Fact]
        public async Task Signs_before_the_reply_say_nothing_about_a_pause_in_it()
        {
            using var client = Client(Working.Concat(Text).Append((2500, End)), Working.Concat(Text).Concat(Working).Append((Never, End)));
            Assert.Equal("w0 w1 w2 end", (await AskAsync(client)).Content);
            await IsGivenUpSoonAsync(client);
        }

        [Fact]
        public async Task A_few_empty_lines_at_once_are_no_signs()
        {
            using var client = Client(new[] { (0, Empty), (0, Empty), (0, Empty), (0, Comment), (0, Comment), (2500, End) });
            Assert.Equal("end", (await AskAsync(client)).Content);
        }

        [Fact]
        public void Four_missed_signs_are_waited_for_and_at_least_the_shortest_wait()
        {
            var minute = TimeSpan.FromSeconds(60);
            Assert.Equal(minute, SignsOfLife.Wait(TimeSpan.FromSeconds(10), minute));
            Assert.Equal(TimeSpan.FromSeconds(100), SignsOfLife.Wait(TimeSpan.FromSeconds(25), minute));

            var signs = new SignsOfLife();
            var count = new SignsOfLife.Count();
            signs.Seen(count, false, TimeSpan.FromSeconds(10));
            Assert.Null(signs.Every(false)); // one can be chance
            signs.Seen(count, false, TimeSpan.FromSeconds(12));
            Assert.Equal((TimeSpan.FromSeconds(12), (TimeSpan?)null), (signs.Every(false), signs.Every(true)));
        }

        [Fact]
        public async Task Buffered_terminal_returned_after_idle_disposal_is_not_success()
        {
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 60 }, new Replies(new[] { new[] { (Never, End) } }, returnAfterClose: true)) { LostAfter = TimeSpan.FromSeconds(1) };
            LearnSigns(client);
            var ex = await Assert.ThrowsAsync<LlmException>(() => AskAsync(client));
            Assert.Contains("not even the sign", ex.Message);
        }

        [Fact]
        public async Task Caller_cancellation_still_wins_over_a_buffered_terminal()
        {
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 60 }, new Replies(new[] { new[] { (Never, End) } }, returnAfterClose: true));
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hello") } }, NullStreamObserver.Instance, cancel.Token));
        }

        [Fact]
        public async Task Missed_monotonic_deadline_cannot_be_reset_by_late_terminal_before_timer_dispatch()
        {
            var clock = new FakeClock();
            using var client = VirtualClient(clock, 60, (2000, End));
            LearnSigns(client);
            var ex = await Assert.ThrowsAsync<LlmException>(() => AskAsync(client));
            Assert.Contains("not even the sign", ex.Message);
        }

        [Fact]
        public async Task Repeated_keepalive_cannot_renew_expired_no_progress_budget()
        {
            var clock = new FakeClock();
            using var client = VirtualClient(clock, 5, (4000, Comment), (4000, Comment), (4000, Comment), (0, End));
            client.KeepAliveSpans = 2;
            var ex = await Assert.ThrowsAsync<LlmException>(() => AskAsync(client));
            Assert.Contains("progress", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Slow_prompt_keepalive_within_budget_and_accepted_terminal_survives_late_optional_tail()
        {
            var clock = new FakeClock();
            using var client = VirtualClient(clock, 5, (4000, Comment), (4000, Comment), (1000, End), (9000, "data: [DONE]\n\n"));
            client.KeepAliveSpans = 2;
            Assert.Equal("end", (await AskAsync(client)).Content);
        }

        [Fact]
        public async Task First_response_latency_is_not_a_keepalive_interval()
        {
            var clock = new FakeClock();
            using var client = VirtualClient(clock, 60, (12000, Empty), (150, Comment), (150, Comment), (2000, End));
            client.Signs.Apart = TimeSpan.FromMilliseconds(50);
            var ex = await Assert.ThrowsAsync<LlmException>(() => AskAsync(client));
            Assert.Contains("not even the sign", ex.Message);
        }

        [Fact]
        public async Task Sse_read_does_not_wait_for_a_blocked_caller_context_before_dispatching_data()
        {
            var held = new HoldingContext();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = new SignalledObserver();
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 60 }, new GatedHandler(release.Task));
            var old = SynchronizationContext.Current;
            Task<ChatResponse> pending;
            SynchronizationContext.SetSynchronizationContext(held);
            try { pending = client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hello") } }, observer, CancellationToken.None); }
            finally { SynchronizationContext.SetSynchronizationContext(old); }
            release.TrySetResult(true);
            try
            {
                // The response data must reach the observer while the caller's context cannot run.
                // Old code posts the read continuation there instead, which wins this deterministic race.
                var first = await Task.WhenAny(observer.Seen.Task, held.FirstPost.Task, Task.Delay(5000));
                Assert.Same(observer.Seen.Task, first);
                Assert.NotSame(held, observer.Context);
            }
            finally
            {
                // Completion of the public async method may legitimately return to the caller context.
                // Release that context even on RED, without leaving a background request behind.
                for (int i = 0; i < 500 && !pending.IsCompleted; i++)
                {
                    held.Drain();
                    if (!pending.IsCompleted) await Task.Delay(10);
                }
                held.Drain();
            }
            Assert.Equal("end", (await pending).Content);
        }

        sealed class HeldCallback
        {
            public SendOrPostCallback Action { get; }
            public object? State { get; }
            public HeldCallback(SendOrPostCallback action, object? state) { Action = action; State = state; }
        }

        sealed class HoldingContext : SynchronizationContext
        {
            readonly System.Collections.Concurrent.ConcurrentQueue<HeldCallback> _queue = new();
            public TaskCompletionSource<bool> FirstPost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public override void Post(SendOrPostCallback d, object? state)
            {
                _queue.Enqueue(new HeldCallback(d, state));
                FirstPost.TrySetResult(true);
            }
            public void Drain()
            {
                var before = Current;
                SetSynchronizationContext(this);
                try { while (_queue.TryDequeue(out var queued)) queued.Action(queued.State); }
                finally { SetSynchronizationContext(before); }
            }
        }

        sealed class SignalledObserver : IStreamObserver
        {
            public TaskCompletionSource<bool> Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public SynchronizationContext? Context { get; private set; }
            public void OnTextDelta(string text)
            {
                Context = SynchronizationContext.Current;
                Seen.TrySetResult(true);
            }
            public void OnReasoningDelta(string text) { }
        }

        sealed class GatedHandler : HttpMessageHandler
        {
            readonly Task _release;
            public GatedHandler(Task release) => _release = release;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new GatedLines(_release)) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(response);
            }

            sealed class GatedLines : MemoryStream
            {
                readonly Task _release;
                bool _sent;
                public GatedLines(Task release) => _release = release;
                public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
                {
                    if (_sent) return 0;
                    _sent = true;
                    await _release.ConfigureAwait(false);
                    return Encoding.UTF8.GetBytes(End, 0, End.Length, buffer, offset);
                }
            }
        }

        static void LearnSigns(OpenAiChatClient client)
        {
            client.Signs.Apart = TimeSpan.FromMilliseconds(50);
            var count = new SignsOfLife.Count();
            client.Signs.Seen(count, false, TimeSpan.FromMilliseconds(150));
            client.Signs.Seen(count, false, TimeSpan.FromMilliseconds(150));
            Assert.NotNull(client.Signs.Every(false));
        }

        sealed class FakeClock
        {
            public TimeSpan Now { get; private set; }
            public void Advance(int millis) => Now += TimeSpan.FromMilliseconds(millis);
        }

        static OpenAiChatClient VirtualClient(FakeClock clock, int idle, params (int, string)[] reply)
        {
            var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = idle }, new Replies(new[] { reply }, advance: clock.Advance)) { LostAfter = TimeSpan.FromSeconds(1) };
            client.MonotonicClock = () => clock.Now;
            return client;
        }

        /// <summary>One list of lines for each request, each line after a pause (ms).</summary>
        sealed class Replies : HttpMessageHandler
        {
            readonly (int Pause, string Line)[][] _replies;
            int _next;
            readonly bool _returnAfterClose;
            readonly Action<int>? _advance;
            public Replies((int, string)[][] replies, bool returnAfterClose = false, Action<int>? advance = null) { _replies = replies; _returnAfterClose = returnAfterClose; _advance = advance; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Lines(_replies[_next++], _returnAfterClose, _advance)) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(response);
            }

            sealed class Lines : MemoryStream
            {
                readonly (int Pause, string Line)[] _lines;
                readonly CancellationTokenSource _closed = new();
                int _at;
                readonly bool _returnAfterClose;
                readonly Action<int>? _advance;
                public Lines((int, string)[] lines, bool returnAfterClose, Action<int>? advance) { _lines = lines; _returnAfterClose = returnAfterClose; _advance = advance; }

                public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
                {
                    if (_at == _lines.Length) return 0;
                    var (pause, line) = _lines[_at++];
                    try
                    {
                        if (_advance != null) _advance(pause);
                        else if (pause > 0) await Task.Delay(pause == Never ? Timeout.Infinite : pause, _closed.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!_returnAfterClose) return 0; // response closed during a read
                    }

                    return Encoding.UTF8.GetBytes(line, 0, line.Length, buffer, offset);
                }

                protected override void Dispose(bool disposing) { _closed.Cancel(); base.Dispose(disposing); }
            }
        }
    }
}
