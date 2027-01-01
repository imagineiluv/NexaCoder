using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Agent;
using NexaCoder.Tools;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class ClipboardScenarioTests
    {
        const string Source = "EQP\tHCM\tTC\nBlock1 LOT_ID\t\t\n\t\t\n\tHCM -> TC S6F11\t\n\t\tTC -> HCM S6F12\n";

        static async Task<ToolResult> Call(string text, string view, JsonObject? additional = null, int budget = 10000)
        {
            var store = new ClipboardTables();
            string id = store.Add(ClipboardTable.TryParse(text)!).Split(' ')[1];
            var args = new JsonObject { ["id"] = id, ["view"] = view, ["headerRow"] = 1, ["startRow"] = 2, ["rowCount"] = 100 };
            if (additional is not null)
                foreach (var item in additional) args[item.Key] = item.Value?.DeepClone();
            var config = new NexaConfig();
            config.Limits.ToolOutputMaxChars = budget;
            return await Assert.Single(store.Tools).ExecuteAsync(new ToolArgs(args), new ToolContext { Config = config }, CancellationToken.None);
        }

        static string Profile(string from = "client", string to = "tc", bool second = true)
        {
            var steps = new JsonArray(new JsonObject { ["t"] = 0, ["from"] = from, ["to"] = to, ["msg"] = "S6F11", ["link"] = "tc", ["items"] = new JsonArray(new JsonArray("DATAID", "1"), new JsonArray("CEID", "9001")), ["text"] = "Synthetic event", ["expect"] = "Match", ["limit"] = "3초" });
            if (second) steps.Add(new JsonObject { ["t"] = 1, ["from"] = to, ["to"] = from, ["msg"] = "S6F12", ["link"] = "tc", ["reply"] = true, ["items"] = new JsonArray(new JsonArray("ACKC6", "0")), ["text"] = "Synthetic ack", ["expect"] = "Match", ["limit"] = "3초" });
            return new JsonObject
            {
                ["schema"] = "nexa-scenario/0.1",
                ["id"] = "fixture", ["name"] = "fixture",
                ["participants"] = new JsonArray(new JsonObject { ["id"] = "plc", ["name"] = "EQP" }, new JsonObject { ["id"] = "client", ["name"] = "HCM" }, new JsonObject { ["id"] = "tc", ["name"] = "TC" }),
                ["modes"] = new JsonArray(new JsonObject { ["id"] = "test", ["name"] = "Test", ["target"] = new JsonArray("client"), ["hide"] = new JsonArray(), ["caution"] = false }),
                ["links"] = new JsonArray(new JsonObject { ["id"] = "tc", ["name"] = "TC", ["client"] = "tc", ["server"] = "client", ["kind"] = "hsms", ["address"] = "127.0.0.1:57931" }),
                ["messages"] = new JsonObject { ["S6F11"] = new JsonObject { ["kind"] = "secs", ["title"] = "event", ["body"] = new JsonArray("DATAID:U4", "CEID:U4", new JsonArray()) }, ["S6F12"] = new JsonObject { ["kind"] = "secs", ["title"] = "ack", ["body"] = "ACKC6:B" } },
                ["scenarios"] = new JsonArray(new JsonObject { ["id"] = "T1", ["name"] = "Status", ["steps"] = steps })
            }.ToJsonString();
        }

        static JsonObject Validation(string profile) => new JsonObject
        {
            ["profileJson"] = profile, ["scenario"] = "T1", ["mode"] = "test",
            ["participants"] = new JsonObject { ["EQP"] = "plc", ["HCM"] = "client", ["TC"] = "tc" }
        };

        [Fact]
        public async Task Scenario_view_classifies_lanes_and_explicit_direction_without_losing_row_provenance()
        {
            var result = await Call(Source, "scenario");
            Assert.False(result.IsError);
            Assert.Contains("R2 C1 EQP", result.Output);
            Assert.Contains("BLOCK", result.Output);
            Assert.Contains("LOT_ID", result.Output);
            Assert.Contains("R4 C2 HCM", result.Output);
            Assert.Contains("S6F11 HCM->TC explicit", result.Output);
            Assert.Contains("R5 C3 TC", result.Output);
            Assert.Contains("S6F12 TC->HCM explicit", result.Output);
            Assert.Contains("range=2..5", result.Output);
            Assert.Contains("nextRow=end", result.Output);
        }

        [Fact]
        public async Task No_arrow_is_unknown_even_if_standard_message_and_lane_would_suggest_direction()
        {
            var result = await Call("EQP\tHCM\tTC\n\tS6F11\t\n\t\tS6F12", "scenario");
            Assert.Contains("S6F11 direction-unknown", result.Output);
            Assert.Contains("S6F12 direction-unknown", result.Output);
            Assert.DoesNotContain("HCM->TC explicit", result.Output);
        }

        [Theory]
        [InlineData("scenario")]
        [InlineData("validate_scenario")]
        public async Task Scenario_header_row_is_not_data_and_error_gives_exact_next_row(string view)
        {
            var invalidArgs = Validation(Profile());
            invalidArgs["startRow"] = 1;
            var bad = await Call(Source, view, invalidArgs);
            Assert.True(bad.IsError);
            Assert.Contains("startRow=2", bad.Output);
            Assert.Contains("headerRow=1", bad.Output);
            Assert.DoesNotContain("sourceSecsValid=true", bad.Output);

            // The caller must correct it explicitly; no row is skipped by the tool.
            invalidArgs["startRow"] = 2;
            var ok = await Call(Source, view, invalidArgs);
            Assert.False(ok.IsError);
            Assert.Contains("range=2..5", ok.Output);
        }

        [Fact]
        public async Task File_scenario_header_error_gives_the_explicit_offset_correction()
        {
            using var repo = new TempRepo();
            repo.Write("scenario.tsv", Source);
            var bad = await new ReadTool().Run(repo.Context(), new { path = "scenario.tsv", view = "scenario", headerRow = 1, offset = 1 });
            Assert.True(bad.IsError);
            Assert.Contains("offset=2", bad.Output);
            Assert.Contains("headerRow=1", bad.Output);
        }

        [Fact]
        public async Task Duplicate_or_missing_lane_is_not_guessed()
        {
            Assert.True((await Call("EQP\tHCM\tHCM\n\tS6F11\t", "scenario")).IsError);
        }

        [Fact]
        public async Task Long_sparse_text_file_uses_same_exact_table_coordinates_without_wasting_blank_columns()
        {
            using var repo = new TempRepo();
            var rows = Enumerable.Range(1,166).Select(i =>
            {
                var cells = new string[42];
                cells[40] = "value-" + i;
                return string.Join("\t", cells);
            });
            repo.Write("scenario.txt", string.Join("\n", rows));
            var context = repo.Context();
            var compact = await new ReadTool().Run(context, new { path = "scenario.txt" });
            var physical = await new ReadTool().Run(context, new { path = "scenario.txt", view = "raw" });
            Assert.False(compact.IsError);
            Assert.Contains("rows=166 columns=42", compact.Output);
            Assert.Contains("R1 C41=\"value-1\"", compact.Output);
            Assert.Contains("R166 C41=\"value-166\"", compact.Output);
            Assert.Contains("nextRow=end", compact.Output);
            Assert.Contains("view=raw", compact.Output);
            Assert.DoesNotContain("\t", compact.Output);
            Assert.Contains("lines 1-166 of 166", physical.Output);
            Assert.True(TokenEstimator.Estimate(compact.Output) < TokenEstimator.Estimate(physical.Output) * 0.8, compact.Output);
        }

        [Fact]
        public async Task Table_view_pages_logical_rows_preserving_quoted_CRLF_and_trailing_empty_columns()
        {
            using var repo = new TempRepo();
            repo.Write("scenario.tsv", "EQP\tHCM\tTC\t\r\n\" A\tB \"\t\"one\r\ntwo\"\t\"a\"\"b\"\t\r\n\t\t\t\r\n");
            var context = repo.Context();
            var first = await new ReadTool().Run(context, new { path = "scenario.tsv", view = "table", offset = 2, limit = 1 });
            Assert.False(first.IsError);
            Assert.Contains("rows=3 columns=4", first.Output);
            Assert.Contains("range=2..2", first.Output);
            Assert.Contains("C1=\" A\\tB \"", first.Output);
            Assert.Contains("C2=\"one\\r\\ntwo\"", first.Output);
            Assert.Contains("C3=\"a\\\"b\"", first.Output);
            Assert.Contains("nextRow=3", first.Output);
            var next = await new ReadTool().Run(context, new { path = "scenario.tsv", view = "table", offset = 3, limit = 1 });
            Assert.Contains("range=3..3", next.Output);
            Assert.Contains("nextRow=end", next.Output);
            Assert.DoesNotContain("R3 C", next.Output);
        }

        [Fact]
        public async Task File_scenario_view_preserves_explicit_arrow_and_unknown_direction()
        {
            using var repo = new TempRepo();
            repo.Write("scenario.txt", "EQP\tHCM\tTC\n\tHCM -> TC S6F11\t\n\t\tS6F12");
            var result = await new ReadTool().Run(repo.Context(), new { path = "scenario.txt", view = "scenario", headerRow = 1, offset = 2 });
            Assert.False(result.IsError);
            Assert.Contains("R2 C2 HCM S6F11 HCM->TC explicit", result.Output);
            Assert.Contains("R3 C3 TC S6F12 direction-unknown", result.Output);
            Assert.Contains("view=table", result.Output);
        }

        [Fact]
        public async Task File_scenario_validation_refuses_unknown_direction()
        {
            using var repo = new TempRepo();
            repo.Write("scenario.tsv", Source);
            var args = Validation(Profile());
            args["path"] = "scenario.tsv"; args["view"] = "validate_scenario"; args["headerRow"] = 1; args["offset"] = 2;
            var read = new ReadTool();
            var good = await read.ExecuteAsync(new ToolArgs(args), repo.Context(), CancellationToken.None);
            Assert.False(good.IsError);
            Assert.Contains("canonicalValidation=required", good.Output);
            repo.Write("scenario.tsv", Source.Replace("TC -> HCM S6F12", "S6F12"));
            var bad = await read.ExecuteAsync(new ToolArgs(args), repo.Context(), CancellationToken.None);
            Assert.True(bad.IsError);
            Assert.Contains("R5", bad.Output);
        }

        [Fact]
        public async Task Raw_file_read_remains_physical_and_malformed_table_cannot_be_guessed()
        {
            using var repo = new TempRepo();
            repo.Write("scenario.tsv", "a\tb\nc\n");
            var read = new ReadTool();
            var context = repo.Context();
            var bad = await read.Run(context, new { path = "scenario.tsv", view = "table" });
            Assert.True(bad.IsError);
            Assert.Contains("rectangular", bad.Output);
            var raw = await read.Run(context, new { path = "scenario.tsv", offset = 2, limit = 1 });
            Assert.False(raw.IsError);
            Assert.Contains("lines", raw.Output);
            Assert.DoesNotContain("encoding=", raw.Output);
        }

        [Fact]
        public async Task Table_view_rejects_stale_source_revision_and_tiny_output_budget()
        {
            using var repo = new TempRepo();
            repo.Write("scenario.tsv", "a\tb\nc\td");
            var context = repo.Context();
            var read = new ReadTool();
            var stale = await read.Run(context, new { path = "scenario.tsv", view = "table", sourceRevision = new string('0',64) });
            Assert.True(stale.IsError);
            Assert.Contains("changed", stale.Output);
            context.Config.Limits.ToolOutputMaxChars = 50;
            var tiny = await read.Run(context, new { path = "scenario.tsv", view = "table" });
            Assert.True(tiny.IsError);
        }

        [Theory]
        [InlineData("scenario")]
        [InlineData("validate_scenario")]
        public async Task File_scenario_summary_does_not_unlock_reference_edit(string view)
        {
            using var repo = new TempRepo();
            string file = repo.Write("scenario.tsv", Source);
            var context = repo.Context();
            var args = Validation(Profile());
            args["path"] = "scenario.tsv"; args["view"] = view; args["headerRow"] = 1; args["offset"] = 2;
            var result = await new ReadTool().ExecuteAsync(new ToolArgs(args), context, CancellationToken.None);
            Assert.False(result.IsError);
            Assert.False(context.Tracker.HasRead(file));
            Assert.False(context.Tracker.IsShown(file));
            var edit = await new EditTool().Run(context, new { path = "scenario.tsv", old_string = "S6F11", new_string = "S6F13" });
            Assert.True(edit.IsError);
            Assert.Equal(Source, repo.Read("scenario.tsv"));
            var exact = await new ReadTool().Run(context, new { path = "scenario.tsv", view = "table" });
            Assert.False(exact.IsError);
            Assert.True(context.Tracker.HasRead(file));
        }

        [Fact]
        public async Task Validated_scenario_output_is_not_reference_read_evidence_for_file_contract()
        {
            using var repo = new TempRepo();
            repo.Write("scenario.tsv", Source);
            var config = new NexaConfig(); config.Llm.Model = "glm-5.2"; config.Agent.SelfReview = false; config.Build.Verify = "off";
            var args = Validation(Profile());
            args["path"] = "scenario.tsv"; args["view"] = "validate_scenario"; args["headerRow"] = 1; args["offset"] = 2;
            var llm = new ScriptedLlm().ThenCall("read", args).ThenCall("write", new { path = "result.txt", content = "not source" }).ThenAnswer("Done.").ThenAnswer("Done.");
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new WriteTool());
            var agent = new CodingAgent(llm, tools, repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync("Read scenario.tsv and create result.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains(agent.Session.History, m => (m.Content ?? "").Contains("sourceSecsValid=true"));
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.False(System.IO.File.Exists(repo.Path_("result.txt")));
        }

        [Fact]
        public async Task Batch_source_validation_success_is_not_reference_file_read_evidence()
        {
            using var repo = new TempRepo();
            string path = repo.Write("scenario.tsv", Source);
            var config = new NexaConfig(); config.Llm.Model = "glm-5.2"; config.Agent.SelfReview = false; config.Build.Verify = "off";
            var args = Validation(Profile());
            args["path"] = "scenario.tsv"; args["view"] = "validate_scenario"; args["headerRow"] = 1; args["offset"] = 2;
            var llm = new ScriptedLlm().ThenCall("batch_read", new { calls = new[] {
                new { tool = "read", arguments = (object)args },
                new { tool = "file_info", arguments = (object)new { path = "scenario.tsv" } }
            }}).ThenCall("write", new { path = "result.txt", content = "not source" }).ThenAnswer("Done.").ThenAnswer("Done.");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, StandardTools.Create(null, null, preferBatchForIndependentReads: () => true), context, new SystemPromptBuilder(repo.Root, config, ""));
            var result = await agent.RunAsync("Read scenario.tsv and create result.txt.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains(agent.Session.History, m => (m.Content ?? "").Contains("sourceSecsValid=true"));
            Assert.NotEqual(AgentStopReason.Completed, result.Reason);
            Assert.False(context.Tracker.HasRead(path));
            Assert.False(System.IO.File.Exists(repo.Path_("result.txt")));
        }

        [Fact]
        public async Task Candidate_source_comparison_passes_exact_pair_but_not_reversed_or_missing_step()
        {
            const string source = "EQP\tHCM\tTC\n\tHCM -> TC S6F11\t\n\t\tTC -> HCM S6F12";
            var ok = await Call(source, "validate_scenario", Validation(Profile()));
            Assert.False(ok.IsError);
            Assert.Contains("sourceSecsValid=true", ok.Output);
            Assert.Contains("canonicalValidation=required", ok.Output);
            var reversed = await Call(source, "validate_scenario", Validation(Profile("tc", "client")));
            Assert.True(reversed.IsError);
            Assert.Contains("R2", reversed.Output);
            var missing = await Call(source, "validate_scenario", Validation(Profile(second: false)));
            Assert.True(missing.IsError);
            Assert.Contains("R3", missing.Output);
            var ambiguous = await Call("EQP\tHCM\tTC\n\tS6F11\t\n\t\tS6F12", "validate_scenario", Validation(Profile()));
            Assert.True(ambiguous.IsError);
            Assert.Contains("R2", ambiguous.Output);
        }

        [Fact]
        public async Task Source_message_hidden_by_target_mode_or_skip_is_not_verified()
        {
            const string source = "EQP\tHCM\tTC\n\tHCM -> TC S6F11\t\n\t\tTC -> HCM S6F12";
            var profile = JsonNode.Parse(Profile())!;
            profile["scenarios"]![0]!["steps"]![0]!["modes"] = new JsonArray("other");
            var hidden = await Call(source, "validate_scenario", Validation(profile.ToJsonString()));
            Assert.True(hidden.IsError);
            Assert.Contains("R2", hidden.Output);
            profile["scenarios"]![0]!["steps"]![0]!["modes"] = new JsonArray("test");
            profile["scenarios"]![0]!["steps"]![0]!["skip"] = true;
            var skipped = await Call(source, "validate_scenario", Validation(profile.ToJsonString()));
            Assert.True(skipped.IsError);
            Assert.Contains("R2", skipped.Output);
            profile["scenarios"]![0]!["steps"]![0]!["skip"] = false;
            profile["modes"]![0]!["hide"] = new JsonArray("tc");
            var hiddenLane = await Call(source, "validate_scenario", Validation(profile.ToJsonString()));
            Assert.True(hiddenLane.IsError);
            Assert.Contains("R2", hiddenLane.Output);
        }

        [Fact]
        public async Task Multiple_messages_and_false_pairing_are_not_verified()
        {
            string source = "EQP\tHCM\tTC\n\tHCM -> TC S6F11 S6F12\t";
            var multiple = await Call(source, "validate_scenario", Validation(Profile()));
            Assert.True(multiple.IsError);
            Assert.Contains("R2", multiple.Output);
            source = "EQP\tHCM\tTC\n\tHCM -> TC S6F11\t\n\t\tTC -> HCM S6F12";
            var profile = JsonNode.Parse(Profile())!;
            profile["scenarios"]![0]!["steps"]![1]!["reply"] = false;
            var badReply = await Call(source, "validate_scenario", Validation(profile.ToJsonString()));
            Assert.True(badReply.IsError);
            Assert.Contains("R3", badReply.Output);
        }

        [Fact]
        public async Task Exact_json_revision_is_returned_without_repeating_profile_payload()
        {
            const string source = "EQP\tHCM\tTC\n\tHCM -> TC S6F11\t\n\t\tTC -> HCM S6F12";
            string json = Profile();
            using var sha = System.Security.Cryptography.SHA256.Create();
            string revision = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(json))).Replace("-", "").ToLowerInvariant();
            var result = await Call(source, "validate_scenario", Validation(json));
            Assert.False(result.IsError);
            Assert.Contains("profileRevision=" + revision, result.Output);
            Assert.DoesNotContain("Synthetic event", result.Output);
            Assert.True((await Call(source, "validate_scenario", Validation("{")).ConfigureAwait(false)).IsError);
        }

        [Fact]
        public async Task Scenario_page_is_bounded_and_preserves_continuation()
        {
            var text = "EQP\tHCM\tTC\n" + string.Concat(Enumerable.Repeat("\tHCM -> TC S6F11\t\n", 500));
            var result = await Call(text, "scenario", budget: 1000);
            Assert.False(result.IsError);
            Assert.True(result.Output.Length <= 1000);
            Assert.Contains("nextRow=", result.Output);
            Assert.DoesNotContain("nextRow=end", result.Output);
        }
    }
}