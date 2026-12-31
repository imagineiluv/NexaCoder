using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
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

        [Fact]
        public async Task Duplicate_or_missing_lane_is_not_guessed()
        {
            Assert.True((await Call("EQP\tHCM\tHCM\n\tS6F11\t", "scenario")).IsError);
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