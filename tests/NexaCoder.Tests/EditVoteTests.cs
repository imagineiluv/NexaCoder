using System;
using System.Text.Json;
using System.Collections.Generic;
using NexaCoder.Core.Tools;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class EditVoteTests
    {
        const string Original = "class Shelf\n{\n    int Left(int a, int b)\n    {\n        return a - b;\n    }\n}\n";
        static ChatResponse Edit(string to, string path = "Shelf.cs") => new ChatResponse
        {
            ToolCalls = new[] { new ToolCall(ToolCallIds.New(), "edit",
                JsonSerializer.Serialize(new { path, old_string = "return a - b;", new_string = to })) }
        };

        [Theory]
        [InlineData(null, 1)]
        [InlineData(5, 2)]
        public async Task Default_stops_after_two_identical_single_file_previews_but_explicit_vote_count_keeps_majority(int? configured, int expectedAdditional)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Original);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.EditVotes = configured;
            var context = repo.Context(config: config);
            context.Tracker.Record(repo.Path_("Shelf.cs"));
            var vote = EditVote.For("Fix the bug in Shelf.", config, StandardTools.Create(), context)!;
            int additional = 0;
            var first = Edit("return a >= b ? a - b : 0;");
            var previews = new List<ChangePreview>();
            var previewResult = await StandardTools.Create().Find("edit")!.Run(context.ForPreview(previews), new { path = "Shelf.cs", old_string = "return a - b;", new_string = "return a >= b ? a - b : 0;" });
            Assert.True(previews.Count == 1, previewResult.Output);
            Assert.False(previews[0].Breaks);
            Assert.NotEmpty(EditVote.ChangedLines(previews[0].Before, previews[0].After));
            var picked = await vote.ChooseAsync(first, () =>
            {
                additional++;
                return Task.FromResult(Edit("return a >= b ? a - b : 0;"));
            }, true, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(expectedAdditional, additional);
            Assert.Same(first, picked);
            Assert.Null(vote.Undecided);
            Assert.Equal(Original, repo.Read("Shelf.cs")); // still a preview, not execution
        }

        [Fact]
        public async Task Different_edits_at_the_same_line_still_require_original_majority()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Original);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            var context = repo.Context(config: config);
            context.Tracker.Record(repo.Path_("Shelf.cs"));
            var vote = EditVote.For("Fix the bug in Shelf.", config, StandardTools.Create(), context)!;
            int additional = 0;
            await vote.ChooseAsync(Edit("return a + b;"), () =>
            {
                additional++;
                return Task.FromResult(Edit("return b - a;"));
            }, true, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(2, additional);
        }

        [Fact]
        public async Task Multiple_tool_calls_do_not_qualify_for_early_exact_consensus()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Original);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            var context = repo.Context(config: config);
            context.Tracker.Record(repo.Path_("Shelf.cs"));
            var vote = EditVote.For("Fix the bug in Shelf.", config, StandardTools.Create(), context)!;
            ChatResponse WithOtherCall() => new ChatResponse
            {
                ToolCalls = new[] { Edit("return a + b;").ToolCalls[0], new ToolCall(ToolCallIds.New(), "read", "{\"path\":\"Shelf.cs\"}") }
            };
            int additional = 0;
            await vote.ChooseAsync(WithOtherCall(), () =>
            {
                additional++;
                return Task.FromResult(WithOtherCall());
            }, true, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(2, additional);
        }
    }
}
