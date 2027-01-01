using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Tool calls whose names are a little off.</summary>
    public class ToolCallFixerTests
    {
        static FixedCall Fix(string name, string args = "{}") => ToolCallFixer.Fix(new ToolCall("c1", name, args), StandardTools.Create());

        [Theory]
        [InlineData("findSymbol", "find_symbol")]
        [InlineData("default_api.find-symbol", "find_symbol")]
        [InlineData("find_symbl", "find_symbol")]
        [InlineData("grepp", "grep")]
        [InlineData("replaceSymbol", "replace_symbol")] // the same name, only spelled another way
        [InlineData("edti", "edti")] // a guess, and edit changes files
        [InlineData("run_comand", "run_comand")]
        [InlineData("fetch_mail", "fetch_mail")]
        public void Tool_names(string called, string runs)
        {
            var result = Fix(called);
            Assert.Equal(runs, result.Call.Name);
            Assert.Equal(called != runs, result.NameFixed);
        }

        [Theory]
        [InlineData("read", "{\"file_path\":\"a.cs\"}", "{\"path\":\"a.cs\"}")]
        [InlineData("read", "{\"path\":\"a.cs\",\"start_line\":10,\"end_line\":\"20\"}", "{\"path\":\"a.cs\",\"offset\":10,\"limit\":11}")]
        [InlineData("read", "{\"path\":\"a.cs\",\"startLine\":10}", "{\"path\":\"a.cs\",\"offset\":10}")]
        [InlineData("edit", "{\"path\":\"a\",\"oldString\":\"x\",\"new-string\":\"\"}", "{\"path\":\"a\",\"old_string\":\"x\",\"new_string\":\"\"}")]
        [InlineData("edit", "{\"filename\":\"a\",\"search\":\"x\",\"replace\":\"y\"}", "{\"path\":\"a\",\"old_string\":\"x\",\"new_string\":\"y\"}")]
        [InlineData("grep", "{\"query\":\"x\",\"glob\":\"*.cs\"}", "{\"pattern\":\"x\",\"include\":\"*.cs\"}")]
        [InlineData("grep", "{\"glob\":\"*.cs\"}", null)] // the pattern or the include
        [InlineData("grep", "{\"pattern\":\"x\",\"glob\":\"*.cs\"}", "{\"pattern\":\"x\",\"include\":\"*.cs\"}")]
        [InlineData("edit", "{\"path\":\"a\",\"old\":\"x\",\"find\":\"y\"}", null)] // two for the same argument
        [InlineData("edit", "{\"path\":\"a\",\"old_string\":\"x\",\"replace\":true}", null)] // not a text
        [InlineData("read", "{\"path\":\"a.cs\",\"file\":\"b.cs\"}", null)] // path is given already
        public void Argument_names(string tool, string sent, string? expected)
        {
            var result = Fix(tool, sent);
            Assert.Equal(expected is not null, result.ArgumentsFixed);
            Assert.Equal(expected ?? sent, result.Call.Arguments);
        }

        [Fact]
        public void Unknown_arguments_are_named()
        {
            var result = Fix("read", "{\"path\":\"a.cs\",\"encoding\":\"utf-8\"}");
            Assert.True(result.UnknownArguments);
            Assert.Equal("Ignored unknown parameter(s): encoding. read takes: path, offset, limit, symbol, sheet, view, headerRow, sourceRevision, profileJson, scenario, mode, participants, include_images.", Assert.Single(result.Notes));
            Assert.Empty(Fix("read", "{\"path\":\"a.cs\"}").Notes);
            Assert.Empty(Fix("read", "{\"path\":\"a.xlsx\",\"view\":\"diagram\",\"include_images\":true}").Notes);
            Assert.Empty(Fix("read", "{\"path\":\"a.tsv\",\"view\":\"validate_scenario\",\"headerRow\":1,\"sourceRevision\":\"abc\",\"profileJson\":\"{}\",\"scenario\":\"s\",\"mode\":\"m\",\"participants\":{\"EQP\":\"e\",\"HCM\":\"h\",\"TC\":\"t\"}}").Notes);
        }

        [Fact]
        public async Task The_model_is_told_what_was_fixed_and_what_it_probably_meant()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "hello\n");
            var context = repo.Context();
            var llm = new ScriptedLlm()
                .ThenCall("Read", new { file_path = "a.txt" })
                .ThenCall("edti", new { path = "a.txt", old_string = "hello", new_string = "bye" })
                .ThenAnswer("ok");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""));

            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            var read = llm.Requests[1].Messages.Last().Content!;
            Assert.Contains("hello", read);
            Assert.EndsWith("[note] Read file_path as path. Use the names on the right.", read);
            Assert.StartsWith("ERROR: Unknown tool 'edti'. Did you mean edit? Its parameters: {", llm.Requests[2].Messages.Last().Content);
            Assert.Equal("hello\n", repo.Read("a.txt"));
            Assert.Equal(1, context.Stats[AgentStats.CallsArgumentsFixed]);
            Assert.Equal(1, context.Stats[AgentStats.CallsUnknownTool]);
        }

        [Fact]
        public async Task An_unknown_name_used_twice_makes_the_next_reply_call_the_tool_that_was_meant()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "hello\n");
            var context = repo.Context();
            var llm = new ScriptedLlm()
                .ThenCall("edti", new { path = "a.txt", old_string = "hello", new_string = "bye" })
                .ThenCall("edti", new { path = "a.txt", old_string = "hello", new_string = "bye!" })
                .ThenCall("read", new { file_path = "a.txt" })
                .ThenAnswer("ok");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""));

            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(new[] { null, null, "edit", null }, llm.Requests.Select(r => r.RequiredToolName));
            Assert.Equal(new[] { false, false, true, false }, llm.Requests.Select(r => r.RequireTool));
            Assert.Equal(1, context.Stats[AgentStats.CallsToolForced]);
            Assert.Equal(1, context.Stats["calls.fixed.read: file_path as path"]);
        }

        [Fact]
        public async Task The_arguments_of_an_mcp_tool_are_only_fixed_in_spelling()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.McpServers["srv"] = new McpServerOptions { Command = "unused" };
            using var manager = new McpManager(config, repo.Root, c => new FakeMcpTransport((m, p) => m == "tools/list"
                ? new JsonObject
                {
                    ["tools"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "open",
                        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" }, ["user_name"] = new JsonObject { ["type"] = "string" } } },
                    }),
                }
                : FakeMcpTransport.DefaultHandler(m, p)));
            await manager.StartAsync(null, CancellationToken.None);

            var fix = ToolCallFixer.Fix(new ToolCall("c1", "srv_open", "{\"file\":\"a\",\"userName\":\"b\"}"), StandardTools.Create().AddProvider(manager));

            Assert.Equal("{\"file\":\"a\",\"user_name\":\"b\"}", fix.Call.Arguments);
            Assert.Equal("srv_open: userName as user_name", Assert.Single(fix.Fixes));
        }

        [Fact]
        public async Task The_same_call_with_other_names_counts_as_a_repeat()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "hello\n");
            var context = repo.Context();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("read", new { file = "a.txt" })
                .ThenCall("read_file", new { file_path = "a.txt" })
                .ThenAnswer("ok");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""));

            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(1, context.Stats[AgentStats.CallsRepeatBlocked]);
        }
    }
}
