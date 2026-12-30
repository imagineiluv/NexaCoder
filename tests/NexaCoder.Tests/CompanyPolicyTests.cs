using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The policy file of the company: it takes away, and no setting, answer or command gives it back.</summary>
    public class CompanyPolicyTests
    {
        static CompanyPolicy Policy(TempRepo repo, string json) => CompanyPolicy.LoadFile(repo.Write("policy/policy.json", json));

        static CompanyPolicy Of(object settings)
        {
            using var repo = new TempRepo();
            return Policy(repo, JsonSerializer.Serialize(settings));
        }

        [Fact]
        public void Without_a_policy_file_nothing_is_limited()
        {
            using var repo = new TempRepo();
            var policy = CompanyPolicy.Load(new[] { repo.Path_("policy.json") });
            Assert.False(policy.Exists);
            Assert.True(policy.AllowsAutoApprove && policy.AllowsWeb && !policy.LimitsFolders && !policy.LimitsLlmServers && !policy.LimitsMcpServers);
            Assert.Null(policy.RefuseLlm(new Uri("http://example.com")));
            Assert.Null(policy.RefuseMcp("C:/x.exe", ""));
            Assert.Null(policy.RefusePath("C:/", write: true));
            Assert.Null(policy.RefuseRoot("C:/"));
            Assert.Equal("", policy.Summary);
        }

        [Theory]
        [InlineData("10.20.0.5:8000", "http://10.20.0.5:8000/v1/models", true)]
        [InlineData("10.20.0.5:8000", "http://10.20.0.5:8001/v1", false)]
        [InlineData("10.20.0.5", "https://10.20.0.5/v1", true)]
        [InlineData("10.20.0.5", "http://10.20.0.50/v1", false)]
        [InlineData("10.20.*", "http://10.20.7.9:8000/v1", true)]
        [InlineData("10.20.*", "http://10.200.0.1/v1", false)]
        [InlineData("10.20.*", "http://10.20.evil.example/v1", false)]
        [InlineData("*.corp", "http://llm.CORP:8000/v1", true)]
        [InlineData("*.corp", "http://corp/v1", false)]
        [InlineData("*.corp", "http://llm.corp.example/v1", false)]
        [InlineData("llm.corp", "http://llm.corp@example.com/v1", false)]
        [InlineData("https://llm.corp", "http://llm.corp/v1", false)]
        [InlineData("https://llm.corp/", "https://llm.corp/v1", true)]
        [InlineData("localhost:8080", "http://127.0.0.1:8080/v1", true)]
        [InlineData("[::1]:8080", "http://[::1]:8080/v1", true)]
        [InlineData("*", "http://anything:1/v1", true)]
        public void A_server_is_allowed_by_its_host_and_port(string pattern, string server, bool allowed)
        {
            var refused = Of(new { llmServers = new[] { "other.corp", pattern } }).RefuseLlm(new Uri(server));
            Assert.Equal(allowed, refused is null);
            if (!allowed) Assert.Contains($"(llmServers: other.corp, {pattern})", refused);
        }

        [Theory]
        [InlineData("C:/Tools/server.exe", @"C:\Tools\server.exe", "", true)]
        [InlineData("C:/Tools/server.exe", @"C:\Tools\server.exe", "--port 1", false)]
        [InlineData(@"C:\Tools\server.exe *", @"c:\tools\server.exe", "--port 1", true)]
        [InlineData("C:/Tools/server.exe *", @"C:\Tools\server.exe", "", true)]
        [InlineData("C:/Tools/server.exe *", @"C:\Tools\server.exe.cmd", "", false)]
        [InlineData("\"C:/Program Files/nodejs/npx.cmd\" -y @corp/*", @"C:\Program Files\nodejs\npx.cmd", "-y @corp/files", true)]
        [InlineData("C:/Program Files/nodejs/npx.cmd -y @corp/*", @"C:\Program Files\nodejs\npx.cmd", "-y other", false)]
        [InlineData("http://10.20.0.9:3000", @"C:\Tools\server.exe", "", false)]
        public void An_MCP_program_is_allowed_by_its_full_path_and_arguments(string pattern, string program, string arguments, bool allowed) =>
            Assert.Equal(allowed, Of(new { mcpServers = new[] { pattern } }).RefuseMcp(program, arguments) is null);

        [Theory]
        [InlineData(@"D:\Work\Shop\A.cs", true, true)]
        [InlineData("d:/work", true, true)]
        [InlineData("D:/Workshop/A.cs", false, false)]
        [InlineData("D:/Work/../Secret/A.cs", false, false)]
        [InlineData("D:/Work/Vendor/B.cs", true, false)]
        [InlineData(@"\\server\share\docs\a.docx", true, false)]
        [InlineData(@"\\server\share\other\a.docx", false, false)]
        [InlineData("C:/Users/kim/source/repos/a.cs", true, true)]
        [InlineData("C:/Users/kim/other/source/a.cs", false, false)]
        public void A_folder_is_allowed_with_what_is_below_it(string path, bool read, bool write)
        {
            var policy = Of(new { folders = new[] { "D:/Work", "C:\\Users\\*\\source\\**" }, readOnlyFolders = new[] { "D:/Work/Vendor", "//server/share/docs" } });
            Assert.Equal(read, policy.RefusePath(path, write: false) is null);
            Assert.Equal(write, policy.RefusePath(path, write: true) is null);
        }

        [Theory]
        [InlineData("{\"llmServer\": [\"a\"]}", "there is no setting 'llmServer'. The settings are name, llmServers,")]
        [InlineData("{\"llmServers\": \"a\"}", "llmServers must be a list")]
        [InlineData("{\"llmServers\": null}", "llmServers has no value")]
        [InlineData("{\"llmServers\": [\"\"]}", "llmServers must be text")]
        [InlineData("{\"llmServers\": [\"http://a:8000/v1\"]}", "'http://a:8000/v1' is not a server")]
        [InlineData("{\"llmServers\": [\"a*b.corp\"]}", "has a * in a place that is not possible")]
        [InlineData("{\"mcpServers\": [\"npx -y x\"]}", "nor a program with its full path")]
        [InlineData("{\"folders\": [\"Work\"]}", "is not a full path")]
        [InlineData("{\"folders\": [\"D:/Work/../x\"]}", "must not contain . or ..")]
        [InlineData("{\"allowAutoApprove\": \"no\"}", "allowAutoApprove must be true or false")]
        [InlineData("{\"permissions\": [{\"action\": \"command\", \"effect\": \"allow\"}]}", "A policy only takes away")]
        [InlineData("{\"permissions\": [{\"action\": \"comand\", \"effect\": \"deny\"}]}", "Unknown permission action 'comand'")]
        [InlineData("{\"permissions\": [{\"action\": \"command\", \"pattern\": \"x\", \"effect\": \"deny\"}]}", "not 'pattern'")]
        [InlineData("[]", "the root must be an object")]
        [InlineData("{", "")]
        public void A_policy_that_cannot_be_used_stops_NexaCoder(string json, string problem)
        {
            using var repo = new TempRepo();
            var ex = Assert.Throws<InvalidDataException>(() => Policy(repo, json));
            Assert.StartsWith($"The company policy {repo.Path_("policy/policy.json")} cannot be used, so NexaCoder does not start: ", ex.Message);
            Assert.Contains(problem, ex.Message);
        }

        [Fact]
        public void Every_policy_file_that_is_there_holds()
        {
            using var repo = new TempRepo();
            repo.Write("a/policy.json", "{ /* the PC */ \"llmServers\": [\"10.20.*\"], }");
            repo.Write("a/policy.yaml", "name: Line 3\nallowAutoApprove: false\n");
            repo.Write("b/nexacoder.policy.yml", "llmServers: [\"10.20.0.5\", \"10.30.0.1\"]\nfolders: [\"D:/Work\"]\n");
            var policy = CompanyPolicy.Load(new[] { repo.Path_("a/policy.json"), repo.Path_("b/nexacoder.policy.json") });
            Assert.Equal(3, policy.Files.Count);
            Assert.Null(policy.RefuseLlm(new Uri("http://10.20.0.5:8000")));
            Assert.Contains("nexacoder.policy.yml", policy.RefuseLlm(new Uri("http://10.20.0.6:8000")));
            Assert.Contains("policy.json", policy.RefuseLlm(new Uri("http://10.30.0.1:8000")));
            Assert.Contains("\"Line 3\"", policy.AutoApproveRefused);
            var text = policy.Describe();
            Assert.Contains("Model servers:     10.20.*", text);
            Assert.Contains("Auto-approve:      not allowed", text);
            Assert.Contains("Folders:           D:/Work", text);
        }

        [Fact]
        public void The_example_file_is_a_policy()
        {
            var folder = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "nexacoder.policy.example.json"))) folder = folder.Parent;
            if (folder is null) return; // the tests run from a copy of the binaries
            var policy = CompanyPolicy.LoadFile(Path.Combine(folder.FullName, "nexacoder.policy.example.json"));
            Assert.Null(policy.RefuseLlm(new Uri("http://10.20.0.5:8000/v1")));
            Assert.NotNull(policy.RefusePath("//fileserver/specs/a.docx", write: true));
            Assert.False(policy.AllowsWeb || policy.AllowsAutoApprove);
        }

        [Fact]
        public async Task The_desktop_says_that_the_policy_does_not_allow_a_folder()
        {
            using var repo = new TempRepo();
            repo.Write("home/A.cs", "class A { }");
            using var _ = CompanyPolicy.Use(Of(new { folders = new[] { repo.Path_("work") } }));
            var model = new NexaCoder.Desktop.ViewModels.MainViewModel(a => a(), new NexaCoder.Desktop.Services.DesktopSettings(), repo.Path_("desktop.json"));
            await model.OpenFolderAsync(repo.Path_("home"));
            var notice = model.Feed.Items.OfType<NexaCoder.Desktop.ViewModels.NoticeItem>().Last().Text;
            Assert.StartsWith("The company policy", notice);
            Assert.DoesNotContain("/settings", notice);
            Assert.False(Directory.Exists(repo.Path_("home/.nexacoder")));
        }

        [Fact]
        public async Task No_setting_answer_or_switch_gives_back_what_the_policy_takes()
        {
            using var repo = new TempRepo();
            using var _ = CompanyPolicy.Use(Of(new
            {
                allowAutoApprove = false,
                permissions = new object[]
                {
                    new { action = "command", path = "git push*", effect = "deny" },
                    new { action = "command", effect = "ask" },
                    new { action = "edit", path = "**/*.config", effect = "ask" },
                },
            }));
            var always = new FixedApproval(ApprovalAnswer.Always);
            var engine = new PermissionEngine(new[] { new PermissionRule("*", "**", PermissionEffect.Allow), new PermissionRule("command", "*", PermissionEffect.Allow) }, always, autoApprove: true)
            {
                Saved = new SavedApprovals(repo.Root, repo.Path_("approvals.json")),
            };
            engine.AutoApprove = true;
            engine.SetDefault("command", PermissionEffect.Allow);
            engine.SetDefault("edit", PermissionEffect.Allow);

            Assert.False(engine.AutoApprove);
            var push = await engine.RequestAsync(new PermissionRequest("command", "git push origin main", "push", null), default);
            Assert.False(push.Allowed);
            Assert.Contains("is blocked by the company policy (", push.Reason);
            Assert.Empty(always.Requests);
            for (int i = 1; i <= 2; i++)
            {
                Assert.True((await engine.RequestAsync(new PermissionRequest("command", "dotnet --info", "info", null), default)).Allowed);
                Assert.True((await engine.RequestAsync(new PermissionRequest("edit", "src/App.config", "edit", null), default)).Allowed);
                Assert.Equal(2 * i, always.Requests.Count); // asked each time: "Always" is not kept
            }

            Assert.True((await engine.RequestAsync(new PermissionRequest("edit", "src/A.cs", "edit", null), default)).Allowed);
            Assert.Equal(4, always.Requests.Count);
        }

        [Fact]
        public void The_settings_say_that_auto_approve_and_the_web_stay_off()
        {
            using var repo = new TempRepo();
            var settings = repo.Write("nexacoder.json", "{\"autoApprove\": true, \"web\": {\"enabled\": true}}");
            Assert.True(NexaConfig.Load(repo.Path_("."), appConfigPath: settings).AutoApprove);
            using var _ = CompanyPolicy.Use(Of(new { allowAutoApprove = false, webHosts = new string[0] }));
            var config = NexaConfig.Load(repo.Path_("."), appConfigPath: settings);
            Assert.False(config.AutoApprove);
            Assert.False(config.Web.Enabled);
            Assert.Contains(config.Notices, n => n.StartsWith("autoApprove is off: The company policy", StringComparison.Ordinal));
            config.AutoApprove = config.Web.Enabled = true; // -y, /auto on, /web on
            Assert.False(config.AutoApprove || config.Web.Enabled);
            using var web = new WebTools(config);
            Assert.Empty(web.Tools);
        }

        sealed class Counting : HttpMessageHandler
        {
            public List<Uri> Sent { get; } = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Sent.Add(request.RequestUri!);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[{\"id\":\"m\"}]}", Encoding.UTF8, "application/json") });
            }
        }

        [Theory]
        [InlineData("http://10.20.0.5:8000/v1", null, null)]
        [InlineData("http://10.20.0.5:8000/v1", "none", null)]
        [InlineData("http://10.99.0.5:8000/v1", null, "does not allow the model server http://10.99.0.5:8000 (llmServers: 10.20.0.5, proxy.corp:3128)")]
        [InlineData("http://10.20.0.5:8000/v1", "http://proxy.corp:3128", null)]
        [InlineData("http://10.20.0.5:8000/v1", "http://proxy.corp:3129", "does not allow the proxy http://proxy.corp:3129")]
        public async Task Nothing_is_sent_to_a_model_server_the_policy_does_not_name(string server, string? proxy, string? problem)
        {
            using var _ = CompanyPolicy.Use(Of(new { llmServers = new[] { "10.20.0.5", "proxy.corp:3128" } }));
            var sent = new Counting();
            using var client = new OpenAiChatClient(new LlmOptions { BaseUrl = server, Proxy = proxy }, sent);
            if (problem is null)
            {
                Assert.Equal(new[] { "m" }, await client.ListModelsAsync(default));
                Assert.Single(sent.Sent);
                return;
            }

            var ex = await Assert.ThrowsAsync<LlmException>(() => client.ListModelsAsync(default));
            Assert.Contains(problem, ex.Message);
            Assert.False(ex.IsTransient);
            ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hi") } }, new NullStreamObserver(), default));
            Assert.Contains(problem, ex.Message);
            Assert.Empty(sent.Sent);
        }

        [Fact]
        public async Task A_redirect_does_not_lead_to_another_server()
        {
            using var other = new DesktopTests.LocalServer("from the other server");
            HttpListener? listener = null;
            string url = "";
            for (int port = 18600; listener is null; port++)
            {
                var next = new HttpListener();
                url = $"http://localhost:{port}/";
                next.Prefixes.Add(url);
                try
                {
                    next.Start();
                    listener = next;
                }
                catch (HttpListenerException) when (port < 18700)
                {
                }
            }

            using (listener)
            {
                var answering = Task.Run(async () =>
                {
                    while (true)
                    {
                        var context = await listener.GetContextAsync();
                        context.Response.Redirect(other.Url + "/models");
                        context.Response.Close();
                    }
                });
                using (var free = new OpenAiChatClient(new LlmOptions { BaseUrl = url + "v1" })) Assert.Equal(new[] { "m" }, await free.ListModelsAsync(default));
                using var _ = CompanyPolicy.Use(Of(new { llmServers = new[] { new Uri(url).Authority } }));
                using var client = new OpenAiChatClient(new LlmOptions { BaseUrl = url + "v1" });
                await Assert.ThrowsAnyAsync<Exception>(() => client.ListModelsAsync(default));
                listener.Stop();
                await Assert.ThrowsAnyAsync<Exception>(() => answering);
            }
        }

        [Fact]
        public async Task An_MCP_server_the_policy_does_not_name_is_not_started_or_asked()
        {
            using var repo = new TempRepo();
            var ran = repo.Path_("ran.txt");
            var program = repo.Write("tools/server.cmd", $"@echo x> \"{ran}\"\r\n");
            StdioTransport Server() => new(program, new[] { "--stdio" }, new Dictionary<string, string>(), repo.Root);
            using (CompanyPolicy.Use(Of(new { mcpServers = new[] { "C:/Tools/other.exe *", "http://10.20.0.9:3000" } })))
            {
                using var transport = Server();
                var ex = await Assert.ThrowsAsync<McpException>(() => transport.StartAsync(default));
                Assert.Contains($"does not allow the MCP program {PathUtil.ToSlash(program)} --stdio (mcpServers)", ex.Message);
                var sent = new Counting();
                using var http = new HttpTransport(new Uri("http://10.20.0.8:3000/mcp"), new Dictionary<string, string>(), sent);
                using var client = new McpClient(http);
                ex = await Assert.ThrowsAsync<McpException>(() => client.InitializeAsync("1", TimeSpan.FromSeconds(5), default));
                Assert.Contains("does not allow the MCP server http://10.20.0.8:3000 (mcpServers: http://10.20.0.9:3000)", ex.Message);
                Assert.Empty(sent.Sent);
                Assert.False(File.Exists(ran));
            }

            using var _ = CompanyPolicy.Use(Of(new { mcpServers = new[] { PathUtil.ToSlash(program) + " --stdio" } }));
            using var allowed = Server();
            await allowed.StartAsync(default);
            await McpClientTests.WaitUntil(() => File.Exists(ran));
        }

        [Fact]
        public async Task A_web_address_the_policy_does_not_name_is_refused_without_a_question()
        {
            using var repo = new TempRepo();
            using var _ = CompanyPolicy.Use(Of(new { webHosts = new[] { "wiki.corp", "*.wiki.corp" } }));
            var config = new NexaConfig();
            config.Web.Enabled = true;
            config.Web.AllowDomains.Add("example.com");
            var asked = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(autoApprove: false, prompt: asked, config: config);
            var sent = new Counting();
            using var web = new WebTools(config, sent, (host, ct) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
            var fetch = web.Tools.Single(t => t.Name == "web_fetch");
            var result = await fetch.Run(context, new { url = "https://example.com/a" });
            Assert.True(result.IsError);
            Assert.Contains("does not allow the web address https://example.com (webHosts: wiki.corp, *.wiki.corp)", result.Output);
            Assert.Empty(asked.Requests);
            Assert.Empty(sent.Sent);
            Assert.False((await fetch.Run(context, new { url = "https://wiki.corp/a" })).IsError);
            Assert.Single(sent.Sent);
        }

        [Fact]
        public async Task Only_the_folders_of_the_policy_are_opened_read_and_changed()
        {
            using var repo = new TempRepo();
            var inside = repo.Write("work/Shop/src/A.cs", "class A { }\n");
            repo.Write("work/Shop/Vendor/V.cs", "class V { }\n");
            var secret = repo.Write("home/B.cs", "class B { }\n");
            var share = repo.Write("share/docs/C.cs", "class C { }\n");
            var root = PathUtil.Normalize(repo.Path_("work/Shop"));
            using var _ = CompanyPolicy.Use(Of(new { folders = new[] { repo.Path_("work") }, readOnlyFolders = new[] { repo.Path_("share"), repo.Path_("work/Shop/Vendor") } }));

            Assert.Contains("does not allow", Assert.Throws<InvalidDataException>(() => NexaConfig.Load(repo.Path_("home"))).Message);
            Assert.Contains("allows only reading", Assert.Throws<InvalidDataException>(() => NexaConfig.Load(repo.Path_("share"))).Message);
            var config = NexaConfig.Load(root);
            config.Permissions.Add(new PermissionRule("*", "**", PermissionEffect.Allow));
            config.AutoApprove = true;
            config.Wiki.Path = repo.Path_("home");
            using var app = AppHost.Create(root, config, new FixedApproval(ApprovalAnswer.Yes));
            Assert.Null(app.Wiki);
            Assert.Contains(app.Notices, n => n.Contains("The wiki tools are off."));

            async Task<string> Read(string path) => (await new ReadTool().Run(app.Context, new { path })).Output;
            async Task<string> Write(string path) => (await new WriteTool().Run(app.Context, new { path, content = "class New { }\n" })).Output;
            Assert.Contains("class A", await Read(inside));
            Assert.Contains("class V", await Read("Vendor/V.cs"));
            Assert.Contains("class C", await Read(share));
            Assert.Contains("does not allow", await Read(secret));
            app.Context.HandOver(secret); // attached by hand
            Assert.Contains("does not allow", await Read(secret));
            Assert.DoesNotContain("class B", (await new GrepTool().Run(app.Context, new { pattern = "class", path = repo.Path_("home") })).Output);

            await Write("src/New.cs");
            Assert.True(File.Exists(repo.Path_("work/Shop/src/New.cs")));
            Assert.Contains("allows only reading", await Write("Vendor/New.cs"));
            Assert.Contains("allows only reading", await Write(repo.Path_("share/docs/New.cs")));
            Assert.Contains("does not allow", await Write(repo.Path_("home/New.cs")));
            Assert.False(File.Exists(repo.Path_("work/Shop/Vendor/New.cs")) || File.Exists(repo.Path_("share/docs/New.cs")) || File.Exists(repo.Path_("home/New.cs")));

            Assert.Contains("does not allow", app.RunAddDir($"\"{repo.Path_("home")}\"").Text);
            Assert.True(app.RunAddDir($"\"{repo.Path_("share")}\"").Ok);
        }
    }
}
