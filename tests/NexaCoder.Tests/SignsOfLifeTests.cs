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

        /// <summary>One list of lines for each request, each line after a pause (ms).</summary>
        sealed class Replies : HttpMessageHandler
        {
            readonly (int Pause, string Line)[][] _replies;
            int _next;
            public Replies((int, string)[][] replies) => _replies = replies;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Lines(_replies[_next++])) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(response);
            }

            sealed class Lines : MemoryStream
            {
                readonly (int Pause, string Line)[] _lines;
                readonly CancellationTokenSource _closed = new();
                int _at;
                public Lines((int, string)[] lines) => _lines = lines;

                public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
                {
                    if (_at == _lines.Length) return 0;
                    var (pause, line) = _lines[_at++];
                    try
                    {
                        if (pause > 0) await Task.Delay(pause, _closed.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return 0; // as .NET Framework does at times when a response is closed during a read
                    }

                    return Encoding.UTF8.GetBytes(line, 0, line.Length, buffer, offset);
                }

                protected override void Dispose(bool disposing) { _closed.Cancel(); base.Dispose(disposing); }
            }
        }
    }
}
