using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The context size the server runs with, which 'nexacoder ping' compares with llm.contextWindow.</summary>
    public class ServerContextTests
    {
        /// <summary>Answers the paths of one kind of server; every other path gets what that server says to an unknown address.</summary>
        sealed class Server : HttpMessageHandler
        {
            readonly Dictionary<string, string> _answers;
            readonly (HttpStatusCode Status, string Body) _unknown;

            public Server(Dictionary<string, string> answers, HttpStatusCode unknown = HttpStatusCode.NotFound, string unknownBody = "404 page not found")
            {
                _answers = answers;
                _unknown = (unknown, unknownBody);
            }

            public List<string> Asked { get; } = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Asked.Add(request.RequestUri!.AbsolutePath);
                bool known = _answers.TryGetValue(request.RequestUri.AbsolutePath, out var body);
                return Task.FromResult(new HttpResponseMessage(known ? HttpStatusCode.OK : _unknown.Status)
                {
                    Content = new StringContent(known ? body! : _unknown.Body, Encoding.UTF8, "application/json"),
                });
            }
        }

        static async Task<ServerContext?> AskAsync(Server server, string model, string baseUrl = "http://server/v1")
        {
            using var client = new OpenAiChatClient(new LlmOptions { BaseUrl = baseUrl, Model = model }, server);
            return await client.ServerContextAsync(CancellationToken.None);
        }

        [Fact]
        public async Task Vllm_tells_it_in_its_model_list()
        {
            var server = new Server(new()
            {
                ["/v1/models"] = "{\"object\":\"list\",\"data\":[{\"id\":\"other\",\"max_model_len\":8192},{\"id\":\"qwen3-coder\",\"max_model_len\":32768}]}",
            });

            var context = await AskAsync(server, "qwen3-coder");

            Assert.Equal(32768, context!.Tokens);
            Assert.Equal("max_model_len of /v1/models", context.Source);
            Assert.Equal(new[] { "/v1/models" }, server.Asked);
        }

        [Theory]
        [InlineData("qwen3-coder:30b")]
        [InlineData("gemma4")] // listed as gemma4:latest
        public async Task Ollama_tells_it_for_the_model_in_memory(string model)
        {
            var loaded = model.Contains(":") ? model : model + ":latest";
            var server = new Server(new()
            {
                ["/v1/models"] = "{\"object\":\"list\",\"data\":[{\"id\":\"" + loaded + "\",\"object\":\"model\",\"owned_by\":\"library\"}]}",
                ["/api/ps"] = "{\"models\":[{\"name\":\"embed:latest\",\"model\":\"embed:latest\",\"context_length\":512}," +
                              "{\"name\":\"" + loaded + "\",\"model\":\"" + loaded + "\",\"size_vram\":1,\"context_length\":4096}]}",
            });

            var context = await AskAsync(server, model);

            Assert.Equal(4096, context!.Tokens);
            Assert.Equal("context_length of /api/ps", context.Source);
        }

        [Fact]
        public async Task Lm_studio_tells_what_the_model_was_loaded_with_and_not_what_it_could_take()
        {
            // It answers an address it does not know with 200 and an error.
            var server = new Server(new()
            {
                ["/v1/models"] = "{\"data\":[{\"id\":\"qwen/qwen3-coder\",\"object\":\"model\"}],\"object\":\"list\"}",
                ["/api/v1/models"] = "{\"models\":[{\"type\":\"llm\",\"key\":\"unloaded\",\"loaded_instances\":[],\"max_context_length\":131072}," +
                                     "{\"type\":\"llm\",\"key\":\"qwen/qwen3-coder\",\"max_context_length\":262144,\"loaded_instances\":[" +
                                     "{\"id\":\"qwen/qwen3-coder\",\"config\":{\"context_length\":16384}},{\"id\":\"qwen/qwen3-coder:2\",\"config\":{\"context_length\":8192}}]}]}",
            }, HttpStatusCode.OK, "{\"error\":\"Unexpected endpoint or method. (GET /api/ps)\"}");

            Assert.Equal(8192, (await AskAsync(server, "qwen/qwen3-coder"))!.Tokens); // either may answer
            Assert.Equal(8192, (await AskAsync(server, "qwen/qwen3-coder:2"))!.Tokens);
            Assert.Null(await AskAsync(server, "unloaded"));
        }

        [Fact]
        public async Task An_older_lm_studio_tells_it_at_its_older_address()
        {
            var server = new Server(new()
            {
                ["/api/v0/models"] = "{\"data\":[{\"id\":\"a\",\"state\":\"not-loaded\",\"max_context_length\":32768,\"loaded_context_length\":null}," +
                                     "{\"id\":\"b\",\"state\":\"loaded\",\"max_context_length\":262144,\"loaded_context_length\":81920}]}",
            });

            Assert.Equal(81920, (await AskAsync(server, "b"))!.Tokens);
            Assert.Null(await AskAsync(server, "a"));
        }

        [Theory]
        [InlineData("http://server:8080/v1", "/props")]
        [InlineData("http://server:8080/v1/", "/props")]
        [InlineData("http://server/llm/v1", "/llm/props")]
        public async Task Llama_server_tells_it_whatever_the_model_is_called(string baseUrl, string path)
        {
            var server = new Server(new() { [path] = "{\"default_generation_settings\":{\"id\":0,\"n_ctx\":4096},\"total_slots\":1}" });

            var context = await AskAsync(server, "local", baseUrl);

            Assert.Equal(4096, context!.Tokens);
        }

        [Theory]
        [InlineData("<html>not json</html>")]
        [InlineData("[]")]
        [InlineData("null")]
        [InlineData("{\"data\":\"none\",\"models\":[1,null,{\"name\":5}],\"default_generation_settings\":{\"n_ctx\":\"many\"}}")]
        [InlineData("{\"data\":[{\"id\":\"local\",\"max_model_len\":0}]}")]
        public async Task A_server_that_does_not_say_gives_nothing(string body)
        {
            Assert.Null(await AskAsync(new Server(new(), HttpStatusCode.OK, body), "local"));
        }

        [Fact]
        public async Task Google_is_not_asked()
        {
            var server = new Server(new());

            Assert.Null(await AskAsync(server, "gemini-3.8-flash", "https://generativelanguage.googleapis.com/v1beta/openai"));
            Assert.Empty(server.Asked);
        }

        [Fact]
        public void A_server_with_less_context_than_the_settings_is_a_warning()
        {
            var text = ServerContext.Describe(new ServerContext(4096, "context_length of /api/ps"), 32768);

            Assert.Contains("4,096 tokens on the server (context_length of /api/ps), llm.contextWindow 32,768", text);
            Assert.Contains("warning", text);
            Assert.Contains("set llm.contextWindow to 4096", text);
        }

        [Fact]
        public void Enough_context_or_an_unknown_size_is_not()
        {
            Assert.DoesNotContain("warning", ServerContext.Describe(new ServerContext(32768, "x"), 32768));
            Assert.DoesNotContain("warning", ServerContext.Describe(new ServerContext(65536, "x"), 32768));
            Assert.Contains("does not say", ServerContext.Describe(null, 32768));
        }
    }
}
