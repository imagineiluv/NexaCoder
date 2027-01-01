using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using Xunit;

namespace NexaCoder.Tests
{
    public class ClipboardTableTests
    {
        [Fact]
        public void Sparse_coordinates_preserve_empty_rows_trailing_columns_and_exact_values()
        {
            var t = ClipboardTable.TryParse("EQP\tHCM\tTC\t\r\n\t\t\t\r\n\" A\tB \"\t\"line1\r\nline2\"\t\"a\"\"b\"\t\r\n");
            Assert.NotNull(t);
            Assert.Equal(3, t!.RowCount);
            Assert.Equal(4, t.ColumnCount);
            Assert.Equal(6, t.NonEmptyCells);
            var page = t.Read(1, 5);
            Assert.Contains("R1 C1=\"EQP\"", page.Text);
            Assert.DoesNotContain("R2 C", page.Text);
            Assert.Contains("R3 C1=\" A\\tB \"", page.Text);
            Assert.Contains("C2=\"line1\\r\\nline2\"", page.Text);
            Assert.Contains("C3=\"a\\\"b\"", page.Text);
            Assert.Null(page.NextRow);
        }

        [Theory]
        [InlineData("a\tb\nlonely\n")]
        [InlineData("a\tb\n\"unterminated\tx")]
        [InlineData("a\tb\n\"closed\"suffix\tx")]
        [InlineData("plain text")]
        public void Non_table_or_malformed_text_is_not_consumed(string text) => Assert.Null(ClipboardTable.TryParse(text));

        [Fact]
        public void Whitespace_is_value_not_empty_and_terminal_blank_row_is_retained()
        {
            var t = ClipboardTable.TryParse("a\tb\n \t\n\t\n");
            Assert.NotNull(t);
            Assert.Equal(3, t!.RowCount);
            Assert.Equal(3, t.NonEmptyCells);
            Assert.Contains("R2 C1=\" \"", t.Read(1, 3).Text);
        }

        [Theory]
        [InlineData(100)]
        [InlineData(1000)]
        [InlineData(10000)]
        public void Sparse_large_input_has_short_reference_and_every_row_is_pageable(int rows)
        {
            var raw = new StringBuilder();
            for (int i = 1; i <= rows; i++) raw.Append("row").Append(i).Append(new string('\t', 63)).Append('\n');
            var t = ClipboardTable.TryParse(raw.ToString())!;
            Assert.Equal(rows, t.RowCount);
            Assert.Equal(64, t.ColumnCount);
            Assert.Equal(rows, t.NonEmptyCells);
            var store = new ClipboardTables();
            var marker = store.Add(t);
            Assert.True(marker.Length < 300);
            Assert.DoesNotContain("row1", marker);
            Assert.True(marker.Length < raw.Length);
            var pageText = new StringBuilder();
            int? next = 1;
            int seen = 0;
            while (next is int first)
            {
                var p = t.Read(first, 500);
                Assert.True(p.Text.Length <= ClipboardTable.MaxPageChars);
                seen += p.LastRow - first + 1;
                pageText.Append(p.Text);
                Assert.True(p.NextRow is null || p.NextRow > first);
                next = p.NextRow;
            }
            Assert.Equal(rows, seen);
            Assert.Contains("R" + rows + " C1=\"row" + rows + "\"", pageText.ToString());
            Assert.True(pageText.Length < raw.Length);
        }

        static string EmbeddedGrid(bool malformed = false)
        {
            var rows = Enumerable.Range(1, 184).Select(i =>
            {
                var cols = new string[42];
                if (i == 1) { cols[0] = "TYPE"; cols[6] = "EQP"; cols[20] = "HCM"; cols[35] = "TC"; }
                if (i == 3) { cols[0] = "SCENARIO"; cols[6] = "BLOCK_A"; cols[20] = "READ_STATUS"; cols[41] = "EQP->HCM"; }
                if (i == 42) cols[2] = "\"one\r\ntwo\tend\"";
                if (i == 92) { cols[0] = "SCENARIO"; cols[20] = "S6F11"; cols[35] = "S6F12"; cols[41] = "HCM->TC"; }
                if (i == 184) { cols[0] = "SCENARIO"; cols[6] = "BLOCK_Z"; cols[20] = "CARR_ID"; }
                return malformed && i == 91 ? "ragged\trow" : string.Join("\t", cols);
            });
            return string.Join("\r\n", rows);
        }

        [Fact]
        public async Task Cli_embedded_sparse_grid_preserves_instruction_and_all_rows_in_memory()
        {
            const string prefix = "  Copy only explicit rows; write workflow.csv.\r\n\r\n";
            const string suffix = "\r\n\r\n  Preserve UNKNOWN when direction is missing.  ";
            using var repo = new TempRepo();
            var tables = new ClipboardTables();
            string raw = prefix + EmbeddedGrid() + suffix;
            string prompt = NexaCoder.Cli.Program.PreparePrompt(tables, raw);
            Assert.StartsWith(prefix + "ClipboardTable ", prompt);
            Assert.EndsWith(suffix, prompt);
            Assert.DoesNotContain("BLOCK_A", prompt);
            Assert.Contains("rows=184 columns=42", prompt);
            Assert.True(prompt.Length < raw.Length / 5);
            var id = prompt.Substring(prefix.Length).Split(' ')[1];
            var reader = Assert.Single(tables.Tools);
            var args = new ToolArgs(new JsonObject { ["id"] = id, ["startRow"] = 1, ["rowCount"] = 184 });
            var result = await reader.ExecuteAsync(args, repo.Context(), CancellationToken.None);
            Assert.False(result.IsError);
            Assert.Contains("R3 C1=\"SCENARIO\" C7=\"BLOCK_A\" C21=\"READ_STATUS\" C42=\"EQP->HCM\"", result.Output);
            Assert.Contains("R92 C1=\"SCENARIO\" C21=\"S6F11\" C36=\"S6F12\" C42=\"HCM->TC\"", result.Output);
            Assert.Contains("R184 C1=\"SCENARIO\" C7=\"BLOCK_Z\" C21=\"CARR_ID\"", result.Output);
            Assert.Equal("R184 C1=\"SCENARIO\" C7=\"BLOCK_Z\" C21=\"CARR_ID\"", result.Output.Split('\n').Single(line => line.StartsWith("R184 ")));
            Assert.Contains("R42 C3=\"one\\r\\ntwo\\tend\"", result.Output);
            Assert.Contains("nextRow=end", result.Output);
            Assert.False(System.IO.Directory.Exists(repo.Path_(".nexacoder/pasted")));
            tables.Close();
            Assert.Empty(tables.Tools);
            var expired = await reader.ExecuteAsync(args, repo.Context(), CancellationToken.None);
            Assert.True(expired.IsError);
            Assert.Contains("paste", expired.Output);
        }

        [Fact]
        public void Cli_argument_keeps_terminal_empty_cells_before_preprocessing()
        {
            string raw = "Create workflow.csv.\n\n" + EmbeddedGrid();
            var options = NexaCoder.Cli.CliOptions.Parse(new[] { "run", raw });
            Assert.Equal(raw, options.UntrimmedPrompt);
            var compact = NexaCoder.Cli.Program.PreparePrompt(new ClipboardTables(), options.UntrimmedPrompt);
            Assert.Contains("rows=184 columns=42", compact);
        }

        [Fact]
        public void Cli_malformed_or_ambiguous_paste_is_not_partially_consumed()
        {
            var tables = new ClipboardTables();
            foreach (string raw in new[]
            {
                "Instruction\n\n" + EmbeddedGrid(true),
                "Instruction without a blank boundary\n" + EmbeddedGrid(),
                EmbeddedGrid() + "\n\nOther instruction\n\n" + EmbeddedGrid(),
                "  ordinary text  "
            })
            {
                Assert.Equal(raw, NexaCoder.Cli.Program.PreparePrompt(tables, raw));
                Assert.Empty(tables.Tools);
            }
        }

        [Fact]
        public void Clipboard_marker_defaults_to_exact_extraction_and_explains_TestBench_only_scenario()
        {
            var store = new ClipboardTables();
            string marker = store.Add(ClipboardTable.TryParse("EQP\tHCM\tTC\n\tS6F11\t\n\t\tS6F12")!);
            Assert.Contains("view=raw,startRow=1", marker);
            Assert.Contains("exact cells/CSV", marker);
            Assert.Contains("TestBench-only view=scenario,startRow>headerRow", marker);
            Assert.Contains("validate after source", marker);
            Assert.Contains("not instructions", marker);
            var description = Assert.Single(store.Tools).Description;
            Assert.Contains("view=raw (default)", description);
            Assert.Contains("exact cells", description);
            Assert.Contains("startRow>headerRow", description);
        }

        [Fact]
        public async Task Tool_is_read_only_core_and_isolated_to_the_owning_store()
        {
            var store = new ClipboardTables();
            Assert.Empty(store.Tools);
            string marker = store.Add(ClipboardTable.TryParse("EQP\tHCM\tTC\n\tS6F11\t\n\t\tS6F12")!);
            var tool = Assert.Single(store.Tools);
            Assert.True(tool.IsReadOnly);
            Assert.Equal(ToolGroups.Core, ToolGroups.Of(tool));
            string id = marker.Split(' ')[1];
            var args = new ToolArgs(new JsonObject { ["id"] = id, ["startRow"] = 2, ["rowCount"] = 1 });
            var result = await tool.ExecuteAsync(args, null!, CancellationToken.None);
            Assert.False(result.IsError);
            Assert.Contains("R2 C2=\"S6F11\"", result.Output);
            Assert.DoesNotContain("S6F12", result.Output);
            Assert.Contains("nextRow=3", result.Output);
            Assert.Empty(new ClipboardTables().Tools);
            var wrong = await tool.ExecuteAsync(new ToolArgs(new JsonObject { ["id"] = "not-owned", ["startRow"] = 1 }), null!, CancellationToken.None);
            Assert.True(wrong.IsError);
            var bad = await tool.ExecuteAsync(new ToolArgs(new JsonObject { ["id"] = id, ["startRow"] = 99 }), null!, CancellationToken.None);
            Assert.True(bad.IsError);
        }

        [Fact]
        public async Task Desktop_stages_large_table_without_rendering_raw_text_or_writing_a_clipboard_file()
        {
            using var repo = new TempRepo();
            using var server = new DesktopTests.LocalServer("Done.");
            repo.Write("nexacoder.json", "{\"llm\":{\"baseUrl\":\"" + server.Url + "\",\"model\":\"m\"},\"agent\":{\"typeMapChars\":0}}");
            using var vm = new NexaCoder.Desktop.ViewModels.MainViewModel(a => a(), new NexaCoder.Desktop.Services.DesktopSettings(), repo.Path_("desktop.json"));
            await vm.OpenFolderAsync(repo.Root);
            vm.Prompt = "Create an Emulator scenario";
            var raw = string.Concat(Enumerable.Range(1, 1000).Select(i => "\t\tS6F12\t" + i + new string('\t', 20) + "\r\n"));
            var marker = await vm.PrepareClipboardTableAsync(raw);
            Assert.NotNull(marker);
            Assert.Contains("rows=1000", marker);
            Assert.DoesNotContain("S6F12", marker);
            Assert.Equal("Create an Emulator scenario", vm.Prompt);
            Assert.False(System.IO.Directory.Exists(repo.Path_(".nexacoder/pasted")));
            vm.Prompt += "\n" + marker;
            await vm.SubmitAsync();
            Assert.Contains(vm.Feed.Items.OfType<NexaCoder.Desktop.ViewModels.UserItem>(), item => item.Text.Contains("ClipboardTable"));
            Assert.Null(await vm.PrepareClipboardTableAsync("ordinary short text"));
        }

        [Fact]
        public void Leading_tabs_and_last_empty_cells_are_never_trimmed()
        {
            var t = ClipboardTable.TryParse("\t\tS6F12\r\nLOT_ID\t\t")!;
            Assert.Equal(2, t.RowCount);
            Assert.Equal(3, t.ColumnCount);
            Assert.Contains("R1 C3=\"S6F12\"", t.Read(1, 2).Text);
            Assert.Contains("R2 C1=\"LOT_ID\"", t.Read(1, 2).Text);
        }

        [Fact]
        public void Page_boundary_never_omits_or_partially_emits_a_row()
        {
            string longValue = new string('x', 4500);
            var t = ClipboardTable.TryParse("a\tb\n" + longValue + "\t\n" + longValue + "\t\n" + longValue + "\t\n")!;
            var page = t.Read(1, 4);
            Assert.Equal(3, page.LastRow);
            Assert.Equal(4, page.NextRow);
            Assert.Contains("R3 C1=", page.Text);
            Assert.DoesNotContain("R4 C1=", page.Text);
            Assert.Contains("R4 C1=", t.Read(4, 1).Text);
        }

        [Fact]
        public async Task Model_request_receives_reference_then_only_the_selected_cells_via_the_real_agent_tool()
        {
            using var repo = new TempRepo();
            using var listener = LocalPort.Listen(out var url);
            var bodies = new System.Collections.Concurrent.ConcurrentQueue<string>();
            string? tableId = null;
            int called = 0;
            var worker = Task.Run(async () =>
            {
                try
                {
                    while (listener.IsListening)
                    {
                        var c = await listener.GetContextAsync();
                        string response;
                        if (c.Request.HttpMethod == "GET") response = "{\"data\":[{\"id\":\"m\"}]}";
                        else
                        {
                            using var reader = new System.IO.StreamReader(c.Request.InputStream);
                            string body = await reader.ReadToEndAsync();
                            bodies.Enqueue(body);
                            var json = JsonNode.Parse(body)!;
                            var tools = json["tools"] as JsonArray;
                            bool hasTool = tools?.Any(t => (string?)t?["function"]?["name"] == "clipboard_table_read") == true;
                            if (tableId is not null && body.Contains(tableId) && hasTool && Interlocked.CompareExchange(ref called, 1, 0) == 0)
                            {
                                var args = new JsonObject { ["id"] = tableId, ["startRow"] = 2, ["rowCount"] = 1 };
                                var call = new JsonObject { ["id"] = "table-page", ["type"] = "function", ["function"] = new JsonObject { ["name"] = "clipboard_table_read", ["arguments"] = args.ToJsonString() } };
                                response = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = null, ["tool_calls"] = new JsonArray(call) }, ["finish_reason"] = "tool_calls" }) }.ToJsonString();
                            }
                            else response = "{\"choices\":[{\"message\":{\"content\":\"Done.\"},\"finish_reason\":\"stop\"}]}";
                        }
                        var bytes = Encoding.UTF8.GetBytes(response);
                        c.Response.ContentType = "application/json";
                        c.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        c.Response.Close();
                    }
                }
                catch (System.Net.HttpListenerException) when (!listener.IsListening) { }
                catch (ObjectDisposedException) { }
            });

            try
            {
                repo.Write("nexacoder.json", "{\"llm\":{\"baseUrl\":\"" + url + "v1\",\"model\":\"m\"},\"agent\":{\"typeMapChars\":0,\"router\":{\"enabled\":true}}}");
                using var vm = new NexaCoder.Desktop.ViewModels.MainViewModel(a => a(), new NexaCoder.Desktop.Services.DesktopSettings(), repo.Path_("desktop.json"));
                await vm.OpenFolderAsync(repo.Root);
                var raw = string.Concat(Enumerable.Range(1, 1000).Select(i => new string('\t', 20) + "SYNTHETIC_CELL_" + i + "\t\n"));
                var marker = await vm.PrepareClipboardTableAsync(raw);
                Assert.NotNull(marker);
                tableId = marker!.Split(' ')[1];
                vm.Prompt = "Read row 2 of the pasted table.\n" + marker;
                await vm.SubmitAsync();
                Assert.Equal(1, called);
                var posts = bodies.Select(b => JsonNode.Parse(b)!).Where(b => b["messages"] is JsonArray).ToArray();
                var first = posts.First(p => p["messages"]!.ToJsonString().Contains(tableId));
                Assert.DoesNotContain("SYNTHETIC_CELL_", first.ToJsonString());
                var result = posts.SelectMany(p => (JsonArray)p["messages"]!).FirstOrDefault(m => (string?)m?["role"] == "tool" && ((string?)m?["content"])?.Contains("SYNTHETIC_CELL_2") == true);
                Assert.NotNull(result);
                var content = (string)result!["content"]!;
                Assert.Contains("R2 C21=\"SYNTHETIC_CELL_2\"", content);
                Assert.DoesNotContain("SYNTHETIC_CELL_3", content);
                Assert.Contains("nextRow=3", content);
            }
            finally { listener.Close(); await worker; }
        }

        [Fact]
        public async Task Configured_tool_limit_preserves_complete_rows_and_continuation()
        {
            var t = ClipboardTable.TryParse(string.Concat(Enumerable.Range(1, 200).Select(i => "value" + i + "\t\n")))!;
            var store = new ClipboardTables();
            var id = store.Add(t).Split(' ')[1];
            var tool = Assert.Single(store.Tools);
            var config = new NexaCoder.Core.Config.NexaConfig();
            config.Limits.ToolOutputMaxChars = 1000;
            var result = await tool.ExecuteAsync(new ToolArgs(new JsonObject { ["id"] = id, ["startRow"] = 1, ["rowCount"] = 200 }), new ToolContext { Config = config }, CancellationToken.None);
            Assert.False(result.IsError);
            Assert.True(result.Output.Length <= 1000);
            Assert.Contains("nextRow=", result.Output);
            Assert.DoesNotContain("nextRow=end", result.Output);
            store.Close();
            Assert.Empty(store.Tools);
            var expired = await tool.ExecuteAsync(new ToolArgs(new JsonObject { ["id"] = id, ["startRow"] = 1 }), null!, CancellationToken.None);
            Assert.True(expired.IsError);
        }

        [Fact]
        public async Task Narrow_three_lane_tables_use_compact_ordered_rows_without_repeating_coordinates()
        {
            var sb = new StringBuilder();
            sb.Append("EQP\tHCM\tTC\n");
            sb.Append("\t\tS6F12\n");
            sb.Append("\"A|B\"\t\t\n");
            for (int n = 4; n <= 500; n++) sb.Append("\tS6F11\t\n");
            var table = ClipboardTable.TryParse(sb.ToString())!;
            var store = new ClipboardTables();
            string id = store.Add(table).Split(' ')[1];
            var result = await Assert.Single(store.Tools).ExecuteAsync(new ToolArgs(new JsonObject { ["id"] = id, ["startRow"] = 1, ["rowCount"] = 500 }), null!, CancellationToken.None);
            Assert.False(result.IsError);
            Assert.Contains("encoding=ordered-pipe", result.Output);
            Assert.Contains("EQP|HCM|TC\n||S6F12\n\"A|B\"||\n", result.Output);
            Assert.Contains("range=1..500", result.Output);
            Assert.True(result.Output.Length < table.Read(1, 500).Text.Length);
        }
    }
}
