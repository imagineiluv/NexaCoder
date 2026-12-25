using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A JSON file stays one that can be read, whatever its ending.</summary>
    public class JsonFilesTests
    {
        const string Trigger = "  \"trigger\": { \"tag\": \"REQ\", \"value\": \"1\" },";
        const string Rest = "  \"nodes\": [\n    { \"id\": \"set\", \"writes\": \"ACK = 1\" },\n    { \"id\": \"wait\", \"tag\": \"REQ\" },\n    { \"id\": \"log\", \"message\": \"late\" },\n    { \"id\": \"clear\", \"writes\": \"ACK = 0\" }\n  ],\n  \"edges\": [ \"set -> wait\", \"wait -> clear\" ]";
        const string Workflow = "{\n  \"id\": \"ack\",\n" + Trigger + "\n" + Rest + "\n}\n";

        static async Task<(ToolResult Result, string Text, ToolContext Context)> Edit(string path, string text, string old, string code, string? mode = null)
        {
            using var repo = new TempRepo();
            repo.Write(path, text);
            var context = repo.Context();
            if (mode is not null) context.Config.Agent.SyntaxCheck = mode;
            await new ReadTool().Run(context, new { path });
            var result = await new EditTool().Run(context, new { path, old_string = old, new_string = code });
            return (result, repo.Read(path), context);
        }

        /// <summary>What the model sent: the line it changes, and all lines below it once more.</summary>
        [Fact]
        public async Task Lines_below_the_changed_one_are_not_there_twice()
        {
            var changed = Trigger.Replace("\"1\"", "\"3\"");
            var (result, text, _) = await Edit("workflows/ack.workflow", Workflow, Trigger, changed + "\n" + Rest);
            Assert.False(result.IsError, result.Output);
            Assert.Contains("were not repeated", result.Output);
            Assert.Equal(Workflow.Replace(Trigger, changed), text);

            (result, text, _) = await Edit("workflows/ack.workflow", Workflow, Trigger, Trigger + "\n" + Rest);
            Assert.Contains("The change would leave the file unchanged", result.Output);
            Assert.Equal(Workflow, text);
        }

        [Theory]
        [InlineData("a.workflow", "{ \"id\": \"clear\", \"writes\": \"ACK = 0\" }\n  ],", "{ \"id\": \"clear\", \"writes\": \"ACK = 0\" }\n  ]", "line 10, col 3: JSON '\"' is invalid after a value")]
        [InlineData("a.json", "{ \"id\": \"wait\", \"tag\": \"REQ\" },", "{ \"id\": \"wait\", \"tag\": \"REQ },", "line 6, col ")]
        [InlineData("a.json", "  \"id\": \"ack\",", "  \"id\": \"ack\",\n  \"edges\": [],", "line 11, col 3: JSON \"edges\" is there twice in the same object, first in line 3")]
        [InlineData("a.workflow", "\"wait -> clear\" ]\n}", "\"wait -> clear\" ]\n}\n  \"nodes\": []\n}", "line 12, col 3: JSON '\"' is invalid after a single JSON value")]
        public async Task An_edit_that_breaks_the_json_is_refused(string path, string old, string code, string problem)
        {
            var (result, text, context) = await Edit(path, Workflow, old, code);
            Assert.True(result.IsError);
            Assert.Contains(path + " was not changed: after the change it would not be valid JSON.", result.Output);
            Assert.Contains(problem, result.Output);
            Assert.Contains("Look for lines of the file that new_string has once more", result.Output);
            Assert.Equal(Workflow, text);
            Assert.Equal(1, context.Stats[AgentStats.EditBrokenSyntax]);

            (result, text, _) = await Edit(path, Workflow, old, code, "warn");
            Assert.False(result.IsError);
            Assert.Contains("WARNING: the file now has JSON syntax errors.", result.Output);
            Assert.NotEqual(Workflow, text);
        }

        [Theory]
        [InlineData("appsettings.json", "{\n  // the port\n  \"port\": 1,\n}\n", "\"port\": 1,", "\"port\": 2, // was 1")] // comments and a comma at the end
        [InlineData("broken.json", "{\n  \"port\": 1\n", "\"port\": 1", "\"port\": 2")] // broken before
        [InlineData("events.jsonl", "{ \"a\": 1 }\n{ \"a\": 2 }\n", "{ \"a\": 2 }", "{ \"a\": 3 }\n{ \"a\": 4 }")]
        [InlineData("template.txt", "{name} is here\n", "{name}", "{name")]
        [InlineData("list.json", "[\n  { \"id\": 1 }\n]\n", "{ \"id\": 1 }", "{ \"id\": 1 },\n  { \"id\": 2 }")]
        public async Task Other_edits_are_made(string path, string text, string old, string code)
        {
            var (result, after, _) = await Edit(path, text, old, code);
            Assert.False(result.IsError, result.Output);
            Assert.DoesNotContain("WARNING", result.Output);
            Assert.Equal(text.Replace(old, code), after);
        }

        /// <summary>
        /// The same two lines stand in two places, the second time further in. The model changed the first place, sent the same edit for the second one,
        /// and was told that old_string is gone.
        /// </summary>
        [Theory]
        [InlineData("    \"tag\": \"NEW\",\n    \"item\": \"ITEM\"")]
        [InlineData("    \"tag\": \"NEW\",\n    \"item\": \"ITEM\",")] // with the comma of the file
        public async Task A_comma_at_the_end_does_not_hide_lines_that_stand_further_in(string code)
        {
            const string text = "{\n  \"trigger\": {\n    \"tag\": \"NEW\",\n    \"item\": \"ITEM\",\n    \"value\": \"3\"\n  },\n  \"wait\": {\n    \"properties\": {\n        \"tag\": \"REQ\",\n        \"item\": \"STATE\",\n        \"value\": \"0\"\n    }\n  }\n}\n";
            var (result, after, _) = await Edit("a.workflow", text, "    \"tag\": \"REQ\",\n    \"item\": \"STATE\"", code);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(text.Replace("        \"tag\": \"REQ\",\n        \"item\": \"STATE\",", "        \"tag\": \"NEW\",\n        \"item\": \"ITEM\","), after);

            // The line goes on with more than that: it is another line.
            (result, _, _) = await Edit("a.workflow", text.Replace("\"STATE\",", "\"STATE\", \"more\": 1,"), "    \"tag\": \"REQ\",\n    \"item\": \"STATE\"", code);
            Assert.True(result.IsError);
        }

        [Fact]
        public async Task A_new_json_file_can_be_read()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            var result = await new WriteTool().Run(context, new { path = "a.json", content = "{\n  \"a\": 1\n  \"b\": 2\n}\n" });
            Assert.True(result.IsError);
            Assert.Contains("a.json was not created: the content is not valid JSON.", result.Output);
            Assert.False((await new WriteTool().Run(context, new { path = "a.json", content = "{\n  \"a\": 1,\n  \"b\": 2\n}\n" })).IsError);

            // Written over: the file was JSON before.
            result = await new WriteTool().Run(context, new { path = "a.json", content = "{\n  \"a\": 1,\n  \"b\": 2\n}\n}\n" });
            Assert.True(result.IsError);
            Assert.Contains("would not be valid JSON", result.Output);
        }

        [Fact]
        public void The_text_of_a_problem_has_no_second_place()
        {
            var problem = Assert.Single(JsonChecker.Errors("{ \"a\": 1"));
            Assert.DoesNotContain("LineNumber", problem.Message);
            Assert.False(JsonChecker.IsValid("12"));
            Assert.False(JsonChecker.IsValid(""));
            Assert.True(JsonChecker.IsValid("\n[]"));
        }
    }
}
