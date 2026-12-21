using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The todo list, the project wiki, the type map and Gemini's Google Search.</summary>
    public class PlanningTests
    {
        sealed class Notices : NullAgentObserver
        {
            public List<string> Messages { get; } = new();
            public override void OnNotice(string message) => Messages.Add(message);
        }

        static CodingAgent CreateAgent(TempRepo repo, ILlmClient llm)
        {
            var config = new NexaConfig();
            var ctx = repo.Context(config: config);
            var tools = StandardTools.Create();
            var agent = new CodingAgent(llm, tools, ctx, new SystemPromptBuilder(repo.Root, config, ""));
            tools.Add(new TodoWriteTool(agent.Session));
            return agent;
        }

        static object Todos(params (string Content, string Status)[] items) =>
            new { todos = items.Select(i => new { content = i.Content, status = i.Status }).ToArray() };

        [Fact]
        public async Task The_open_todo_list_follows_the_latest_tool_result_and_stopping_early_is_questioned()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x");
            var llm = new ScriptedLlm()
                .ThenCall("todo_write", Todos(("read a.txt", "in_progress"), ("report", "pending")))
                .ThenCall("read", new { path = "a.txt" })
                .ThenAnswer("a.txt holds x.")
                .ThenCall("todo_write", Todos(("read a.txt", "completed"), ("report", "completed")))
                .ThenAnswer("Done: a.txt holds x.");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("what is in a.txt", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("Done: a.txt holds x.", result.FinalText);
            // After todo_write itself nothing is added; after read the list follows its result, in the request only.
            Assert.DoesNotContain("[your todo list]", llm.Requests[1].Messages.Last().Content);
            Assert.EndsWith("[your todo list]\n- [>] read a.txt\n- [ ] report", llm.Requests[2].Messages.Last().Content);
            Assert.DoesNotContain(agent.Session.History, m => (m.Content ?? "").Contains("[your todo list]"));
            Assert.Contains(observer.Messages, m => m.Contains("open items on its todo list"));
            Assert.Contains("still has open items", llm.Requests[3].Messages.Last().Content);
            Assert.Equal(new[] { false, false, false, true, false }, llm.Requests.Select(r => r.RequireTool)); // only the request after the nudge
            Assert.False(agent.Session.Todos.HasOpen);
        }

        [Fact]
        public async Task A_todo_list_from_an_earlier_request_is_not_repeated()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x");
            var llm = new ScriptedLlm()
                .ThenCall("todo_write", Todos(("first", "pending")))
                .ThenAnswer("Planned.")
                .ThenAnswer("Planned, really.")
                .ThenAnswer("Planned, again.")
                .ThenCall("read", new { path = "a.txt" })
                .ThenAnswer("x");
            var agent = CreateAgent(repo, llm);
            await agent.RunAsync("plan it", new Notices(), CancellationToken.None);

            var result = await agent.RunAsync("now something else", new Notices(), CancellationToken.None);

            Assert.Equal("x", result.FinalText);
            Assert.DoesNotContain("[your todo list]", llm.Requests.Last().Messages.Last().Content);
        }

        [Theory]
        [InlineData("[{\"content\":\"a\",\"status\":\"done\"},{\"content\":\"b\",\"status\":\"in progress\"}]", "- [x] a\n- [>] b")]
        [InlineData("[\"a\", \"b\"]", "- [ ] a\n- [ ] b")]
        public async Task Todo_lists_sent_as_text_or_with_other_words_for_the_status_are_read(string todos, string rendered)
        {
            using var repo = new TempRepo();
            var session = new AgentSession();
            var tool = new TodoWriteTool(session);

            var result = await tool.ExecuteAsync(new ToolArgs(new JsonObject { ["todos"] = todos }), repo.Context(), CancellationToken.None);

            Assert.False(result.IsError, result.Output);
            Assert.Equal(rendered, session.Todos.Render());
        }

        static TempRepo WikiRepo()
        {
            var repo = new TempRepo();
            repo.Write(".team-wiki/wiki/index.md", "---\ntitle: Index\n---\n# Index\nStart with [[architecture]]. Debugging: [[debug/plc-timeouts|PLC timeouts]].\n");
            repo.Write(".team-wiki/wiki/overview/architecture.md", "---\ntitle: Architecture\ntags: [core, startup]\n---\n# Architecture\nThe core starts the drivers, then [[plc-timeouts]].\nOrderService takes orders.\n");
            repo.Write(".team-wiki/wiki/debug/plc-timeouts.md", "# PLC timeouts\nA T1 timeout means the PLC never answered.\nCheck the handshake bit first.\n");
            repo.Write(".team-wiki/wiki/.obsidian/workspace.md", "ignored");
            return repo;
        }

        [Fact]
        public void A_wiki_is_found_in_the_repository_and_its_index_goes_into_the_prompt()
        {
            using var repo = WikiRepo();

            var wiki = ProjectWiki.Find(repo.Root, new WikiOptions());

            Assert.NotNull(wiki);
            Assert.Equal(".team-wiki/wiki", wiki!.Display);
            Assert.Equal(3, wiki.Pages.Count);
            var section = wiki.PromptSection(3000);
            Assert.Contains("in .team-wiki/wiki (3 pages)", section);
            Assert.Contains("Its index:\n# Index\nStart with [[architecture]].", section);
            Assert.DoesNotContain("title: Index", section);
            Assert.Null(ProjectWiki.Find(repo.Root, new WikiOptions { Enabled = false }));
        }

        [Fact]
        public void Wiki_search_ranks_pages_by_the_words_and_shows_the_lines()
        {
            using var repo = WikiRepo();
            var wiki = ProjectWiki.Find(repo.Root, new WikiOptions())!;

            var found = wiki.Search("PLC timeout", 5);

            Assert.StartsWith("[[plc-timeouts]] debug/plc-timeouts.md - PLC timeouts\n  > # PLC timeouts\n  > A T1 timeout means the PLC never answered.", found);
            Assert.Contains("No wiki page mentions", wiki.Search("kafka", 5));
        }

        [Fact]
        public void Wiki_pages_are_read_by_link_with_the_pages_that_link_to_them()
        {
            using var repo = WikiRepo();
            var wiki = ProjectWiki.Find(repo.Root, new WikiOptions())!;

            var page = wiki.Read("[[debug/plc-timeouts|PLC timeouts]]", 0, 12000, out var error);

            Assert.True(page is not null, error);
            Assert.StartsWith("[[plc-timeouts]] .team-wiki/wiki/debug/plc-timeouts.md (", page);
            Assert.Contains("Check the handshake bit first.", page);
            Assert.EndsWith("Linked from: [[index]], [[architecture]]", page);
            Assert.NotNull(wiki.Read("Architecture", 0, 12000, out _));
            Assert.NotNull(wiki.Read("plc", 0, 12000, out _)); // a unique part of a name is enough
            Assert.Null(wiki.Read("nothing-here", 0, 12000, out var missing));
            Assert.Contains("No wiki page is called", missing);
        }

        [Fact]
        public void A_long_wiki_page_comes_in_parts()
        {
            using var repo = new TempRepo();
            repo.Write("wiki/index.md", "# Index\n" + string.Join("\n", Enumerable.Range(0, 500).Select(i => "line " + i)));
            var wiki = ProjectWiki.Find(repo.Root, new WikiOptions())!;

            var first = wiki.Read("index", 0, 2000, out _)!;
            var second = wiki.Read("index", 2000, 2000, out _)!;

            Assert.Contains("More follows: call wiki_read with offset=2000.", first);
            Assert.Contains("(characters 2,000-4,000 of", second);
        }

        [Fact]
        public void A_repository_file_cannot_point_the_wiki_outside_the_repository()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{ \"wiki\": { \"path\": \"C:/Users/someone/secrets\" } }");

            var config = NexaConfig.Load(repo.Root);

            Assert.Null(config.Wiki.Path);
            Assert.Contains(config.Notices, n => n.Contains("wiki.path is ignored"));
        }

        [Fact]
        public void A_wiki_path_that_does_not_exist_is_reported()
        {
            using var repo = new TempRepo();
            var notices = new List<string>();

            Assert.Null(ProjectWiki.Find(repo.Root, new WikiOptions { Path = "docs/none" }, notices));
            Assert.Contains("wiki.path docs/none is not a folder", Assert.Single(notices));
        }

        [Fact]
        public void The_type_map_lists_each_folders_types_without_generated_or_private_ones()
        {
            using var repo = new TempRepo();
            repo.Write("src/Orders/OrderService.cs", "namespace Shop\n{\n    public sealed class OrderService\n    {\n        private class Cache { }\n    }\n\n    internal enum OrderState { New }\n    public record Order(int Id);\n}\n");
            repo.Write("src/Orders/IOrderStore.cs", "namespace Shop;\n[Serializable]\npublic partial interface IOrderStore { }\n");
            repo.Write("src/Orders/Form1.Designer.cs", "partial class Form1 { }\n");
            repo.Write("src/Orders/obj/Gen.cs", "class Generated { }\n");

            var map = ProjectScanner.BuildTypeMap(repo.Root, new NexaCoder.Core.Files.FileWalker(repo.Root), 3000);

            Assert.Contains("- src/Orders: ", map);
            var line = map.Split('\n').Single(l => l.StartsWith("- src/Orders:", StringComparison.Ordinal));
            foreach (var type in new[] { "OrderService", "OrderState (enum)", "Order (record)", "IOrderStore" }) Assert.Contains(type, line);
            foreach (var type in new[] { "Cache", "Form1", "Generated" }) Assert.DoesNotContain(type, map);
        }

        /// <summary>Gemini's answer with one source behind Google's redirect, and the redirect itself.</summary>
        sealed class Google : HttpMessageHandler
        {
            public List<HttpRequestMessage> Requests { get; } = new();
            public string? Body { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                if (request.RequestUri!.Host == "vertexaisearch.cloud.google.com")
                {
                    var moved = new HttpResponseMessage(HttpStatusCode.Found);
                    moved.Headers.Location = new Uri("https://learn.example.com/nuget/restore");
                    return moved;
                }

                Body = await request.Content!.ReadAsStringAsync();
                const string answer = "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Run nuget restore before msbuild.\"}]}," +
                                      "\"groundingMetadata\":{\"groundingChunks\":[{\"web\":{\"uri\":\"https://vertexaisearch.cloud.google.com/grounding-api-redirect/abc\",\"title\":\"learn.example.com\"}}]}}]}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task Gemini_searches_google_and_its_sources_lead_to_the_pages()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Web.Enabled = true;
            config.Web.Search.Provider = "gemini";
            config.Web.Search.ApiKey = "test-key";
            var google = new Google();
            using var web = new WebTools(config, google, (host, _) => Task.FromResult(new[] { IPAddress.Parse("142.250.1.1") }));
            var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);

            var result = await web.Tools.Single(t => t.Name == "web_search").ExecuteAsync(new ToolArgs(new JsonObject { ["query"] = "nuget restore msbuild" }), context, CancellationToken.None);

            Assert.False(result.IsError, result.Output);
            var call = google.Requests[0];
            Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-flash-latest:generateContent", call.RequestUri!.AbsoluteUri);
            Assert.Equal("test-key", call.Headers.GetValues("x-goog-api-key").Single());
            Assert.Contains("\"google_search\":{}", google.Body);
            Assert.Contains("Run nuget restore before msbuild.\n\nSources:\n1. learn.example.com\n   https://learn.example.com/nuget/restore", result.Output);
        }

        /// <summary>Serper.dev answering with Google's results.</summary>
        sealed class Serper : HttpMessageHandler
        {
            public HttpRequestMessage? Request { get; private set; }
            public string? Body { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Request = request;
                Body = await request.Content!.ReadAsStringAsync();
                const string answer = "{\"searchParameters\":{\"q\":\"x\"}," +
                                      "\"answerBox\":{\"snippet\":\"C# 7.3 is the default for .NET Framework.\",\"link\":\"https://learn.example.com/versioning\"}," +
                                      "\"organic\":[{\"title\":\"Language versioning\",\"link\":\"https://learn.example.com/versioning\",\"snippet\":\"The compiler picks a <b>default</b>.\",\"position\":1}," +
                                      "{\"title\":\"No link\"}]}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task Serper_returns_googles_results_and_answer_box()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Web.Enabled = true;
            config.Web.Search.Provider = "serper";
            config.Web.Search.ApiKey = "serper-key";
            config.Web.Search.Language = "ko";
            var serper = new Serper();
            using var web = new WebTools(config, serper, (host, _) => Task.FromResult(new[] { IPAddress.Parse("142.250.1.1") }));
            var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);

            var result = await web.Tools.Single(t => t.Name == "web_search").ExecuteAsync(new ToolArgs(new JsonObject { ["query"] = "c# default version" }), context, CancellationToken.None);

            Assert.False(result.IsError, result.Output);
            Assert.Equal("https://google.serper.dev/search", serper.Request!.RequestUri!.AbsoluteUri);
            Assert.Equal("serper-key", serper.Request.Headers.GetValues("X-API-KEY").Single());
            Assert.Contains("\"q\":\"c# default version\"", serper.Body);
            Assert.Contains("\"hl\":\"ko\"", serper.Body);
            Assert.Contains("Google's answer box (check it in the sources):\nC# 7.3 is the default for .NET Framework. (https://learn.example.com/versioning)\n\nSources:\n" +
                            "1. Language versioning\n   https://learn.example.com/versioning\n   The compiler picks a default.", result.Output);
            Assert.DoesNotContain("No link", result.Output);
        }

        sealed class FakeBrowser : NexaCoder.Tools.Web.IBrowserSearch
        {
            public string? Query { get; private set; }
            public string? Language { get; private set; }

            public Task<NexaCoder.Tools.Web.BrowserSearchResult> GoogleAsync(string query, string? language, CancellationToken cancellationToken)
            {
                Query = query;
                Language = language;
                var hits = new[] { new NexaCoder.Tools.Web.SearchHit("MSBuild restore", "https://learn.example.com/restore", "Use msbuild -t:restore.") };
                return Task.FromResult(new NexaCoder.Tools.Web.BrowserSearchResult(hits, ""));
            }
        }

        [Fact]
        public async Task Google_search_runs_in_the_desktop_apps_browser_and_is_offered_only_there()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Web.Enabled = true;
            config.Web.Search.Provider = "google";
            config.Web.Search.Language = "ko";
            var before = WebTools.Browser;
            try
            {
                WebTools.Browser = null;
                using (var console = new WebTools(config))
                {
                    Assert.DoesNotContain(console.Tools, t => t.Name == "web_search");
                }

                var browser = new FakeBrowser();
                WebTools.Browser = browser;
                using var web = new WebTools(config);
                var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);

                var result = await web.Tools.Single(t => t.Name == "web_search").ExecuteAsync(new ToolArgs(new JsonObject { ["query"] = "nuget restore" }), context, CancellationToken.None);

                Assert.False(result.IsError, result.Output);
                Assert.Equal("nuget restore", browser.Query);
                Assert.Equal("ko", browser.Language);
                Assert.Contains("1. MSBuild restore\n   https://learn.example.com/restore\n   Use msbuild -t:restore.", result.Output);
            }
            finally
            {
                WebTools.Browser = before;
            }
        }

        [Fact]
        public void Gemini_search_uses_the_llm_key_when_the_llm_is_googles()
        {
            using var repo = new TempRepo();
            var app = repo.Write("app.json",
                "{ \"llm\": { \"baseUrl\": \"https://generativelanguage.googleapis.com/v1beta/openai\", \"apiKey\": \"llm-key\" }, " +
                "\"web\": { \"search\": { \"provider\": \"gemini\" } } }");

            var config = NexaConfig.Load(repo.Root, null, null, app);

            Assert.Equal("llm-key", config.Web.Search.ApiKey);
            Assert.True(config.Web.Search.IsConfigured);
        }
    }
}
