using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.Commands;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;
using NexaCoder.Desktop.ViewModels;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The parts of the desktop app that need no window: parsing, commands, settings and the conversation feed.</summary>
    public class DesktopTests
    {
        [Fact]
        public void Unified_diff_rows_carry_line_numbers()
        {
            var diff = LineDiff.Unified("a\nb\nc\nd\n", "a\nB\nc\nd\ne\n", "src/A.cs", context: 1, maxLines: 100).Text;
            var rows = UnifiedDiff.Parse(diff);

            Assert.DoesNotContain(rows, r => r.Text.Contains("src/A.cs"));
            Assert.Equal(DiffLineKind.Hunk, rows[0].Kind);
            var removed = rows.Single(r => r.Kind == DiffLineKind.Removed);
            Assert.Equal(("b", "2", ""), (removed.Text, removed.OldNumber, removed.NewNumber));
            var added = rows.Where(r => r.Kind == DiffLineKind.Added).ToList();
            Assert.Equal(new[] { "B", "e" }, added.Select(r => r.Text));
            Assert.Equal(new[] { "2", "5" }, added.Select(r => r.NewNumber));
            var context = rows.First(r => r.Kind == DiffLineKind.Context);
            Assert.Equal(("a", "1", "1"), (context.Text, context.OldNumber, context.NewNumber));
            Assert.Equal("+", added[0].Sign);
            Assert.Equal("-", removed.Sign);
        }

        [Fact]
        public void New_file_preview_parses_as_added_lines()
        {
            var rows = UnifiedDiff.Parse("new file src/B.cs (2 lines)\n+class B\n+{}\n");
            Assert.Equal(DiffLineKind.Note, rows[0].Kind);
            Assert.Equal(new[] { "class B", "{}" }, rows.Skip(1).Select(r => r.Text));
            Assert.Equal(new[] { "1", "2" }, rows.Skip(1).Select(r => r.NewNumber));
            Assert.Empty(UnifiedDiff.Parse(null));
        }

        [Fact]
        public void Markdown_blocks()
        {
            var blocks = MarkdownParser.Parse(
                "## C# changes\n\nFirst line\nsecond line\n\n- one\n- two\n  more\n1. first\n\n```csharp\nvar x = 1;\n\n// kept\n```\n> quoted\n\n---\n| a | b |\n| - | - |\n");

            Assert.Equal(
                new[] { MdBlockKind.Heading, MdBlockKind.Paragraph, MdBlockKind.ListItem, MdBlockKind.ListItem, MdBlockKind.ListItem, MdBlockKind.Code, MdBlockKind.Quote, MdBlockKind.Rule, MdBlockKind.Table },
                blocks.Select(b => b.Kind));
            Assert.Equal(("C# changes", 2), (blocks[0].Text, blocks[0].Level));
            Assert.Equal("First line\nsecond line", blocks[1].Text);
            Assert.Equal("two\nmore", blocks[3].Text);
            Assert.Equal("1.", blocks[4].Marker);
            Assert.Equal(("var x = 1;\n\n// kept", "csharp"), (blocks[5].Text, blocks[5].Language));
            Assert.Equal("quoted", blocks[6].Text);
        }

        [Fact]
        public void Unclosed_code_fence_takes_the_rest()
        {
            // While an answer streams in, the closing fence has not arrived yet.
            var blocks = MarkdownParser.Parse("Text\n```\nline 1\nline 2");
            Assert.Equal(MdBlockKind.Code, blocks.Last().Kind);
            Assert.Equal("line 1\nline 2", blocks.Last().Text);
        }

        [Fact]
        public void Empty_table_rows_do_not_take_up_space()
        {
            var table = MarkdownParser.ParseTable("| A | B |\n|---|---|\n| | |\n| 1 | |\n| | |");
            Assert.Equal(new[] { "1", "" }, Assert.Single(table!.Rows));
        }

        [Fact]
        public void A_table_has_a_header_aligned_columns_and_rows()
        {
            var block = MarkdownParser.Parse(
                "Stop reasons:\n\n| Value | Line | When |\n| :--- | ---: | :---: |\n| **Completed** | `A.cs:194` | no tool call, check passed |\n" +
                "| | `A.cs:156` | `a \\| b` or <br> two lines |\n| Error | 147\n").Last();

            var table = MarkdownParser.ParseTable(block.Text);

            Assert.NotNull(table);
            Assert.Equal(new[] { "Value", "Line", "When" }, table!.Header);
            Assert.Equal(new[] { MdAlign.Left, MdAlign.Right, MdAlign.Center }, table.Align);
            Assert.Collection(table.Rows,
                r => Assert.Equal(new[] { "**Completed**", "`A.cs:194`", "no tool call, check passed" }, r),
                r => Assert.Equal(new[] { "", "`A.cs:156`", "`a | b` or \n two lines" }, r),
                r => Assert.Equal(new[] { "Error", "147", "" }, r));
        }

        [Theory]
        [InlineData("| a | b |", false)]
        [InlineData("| a | b |\n| not | a separator |", false)]
        [InlineData("| a | b |\n| -", true)] // the separator still streaming in
        public void Lines_that_are_not_a_table_show_as_written(string text, bool table)
        {
            Assert.Equal(MdBlockKind.Table, Assert.Single(MarkdownParser.Parse(text)).Kind);
            Assert.Equal(table, MarkdownParser.ParseTable(text) is not null);
        }

        [Fact]
        public void A_longer_fence_holds_a_shorter_one()
        {
            var blocks = MarkdownParser.Parse("````markdown\n```csharp\nvar x = 1;\n```\n````\nAfter");
            Assert.Equal(MdBlockKind.Code, blocks[0].Kind);
            Assert.Equal("markdown", blocks[0].Language);
            Assert.Equal("```csharp\nvar x = 1;\n```", blocks[0].Text);
            Assert.Equal((MdBlockKind.Paragraph, "After"), (blocks[1].Kind, blocks[1].Text));

            // A line that starts with the fence but goes on (an info string) does not close it.
            blocks = MarkdownParser.Parse("```\na\n```js\nb\n```");
            Assert.Single(blocks);
            Assert.Equal("a\n```js\nb", blocks[0].Text);
        }

        [Fact]
        public void Dunder_names_are_not_bold()
        {
            var spans = MarkdownParser.ParseInline("Override __init__ and __eq__, see __bold text__.");
            Assert.Equal(
                new[] { (MdSpanKind.Text, "Override __init__ and __eq__, see "), (MdSpanKind.Bold, "bold text"), (MdSpanKind.Text, ".") },
                spans.Select(s => (s.Kind, s.Text)));
        }

        [Fact]
        public void Markdown_inline_spans()
        {
            var spans = MarkdownParser.ParseInline("Call `Foo()` with **care** and *style*, not snake_case_name.");
            Assert.Equal(
                new[] { (MdSpanKind.Text, "Call "), (MdSpanKind.Code, "Foo()"), (MdSpanKind.Text, " with "), (MdSpanKind.Bold, "care"), (MdSpanKind.Text, " and "), (MdSpanKind.Italic, "style"), (MdSpanKind.Text, ", not snake_case_name.") },
                spans.Select(s => (s.Kind, s.Text)));
        }

        [Theory]
        [InlineData("// 주석", false)]
        [InlineData("/// <summary>설명</summary>", false)]
        [InlineData("/* 여러 줄\n주석 */\nint x = 1;", false)]
        [InlineData("/help", true)]
        [InlineData("/unknown", true)]
        [InlineData("/diff src/A.cs", true)]
        [InlineData("hello", false)]
        public void Chat_dispatch_distinguishes_comments_from_commands(string input, bool command)
        {
            Assert.Equal(command, PromptInput.IsSlashCommand(input));
        }

        [Fact]
        public void Slash_commands_suggest_and_split()
        {
            Assert.Equal(SlashCommands.All.Count, SlashCommands.Suggest("/").Count);
            Assert.Equal(new[] { "/undo" }, SlashCommands.Suggest("/un").Select(c => c.Name));
            Assert.Empty(SlashCommands.Suggest("/undo now"));
            Assert.Empty(SlashCommands.Suggest("hello"));
            Assert.Equal(("/new", ""), SlashCommands.Split("/Clear"));
            Assert.Equal(("/diff", "src/A.cs b"), SlashCommands.Split("  /diff  src/A.cs b "));
            Assert.Equal(("/exit", ""), SlashCommands.Split("/q"));
            Assert.Equal(SlashCommands.All.Count, SlashCommands.All.Select(c => c.Name).Distinct().Count());
        }

        [Fact]
        public void Desktop_settings_round_trip()
        {
            using var repo = new TempRepo();
            var path = Path.Combine(repo.Root, "settings", "desktop.txt");
            var settings = DesktopSettings.Load(path);
            Assert.True(settings.ShowSidebar);
            Assert.Null(settings.LastFolder);

            for (int i = 0; i < 12; i++) settings.Remember($@"C:\work\p{i}");
            settings.Remember(@"c:\WORK\p5");
            settings.ShowSidebar = false;
            settings.Save(path);

            var loaded = DesktopSettings.Load(path);
            Assert.False(loaded.ShowSidebar);
            Assert.Equal(10, loaded.RecentFolders.Count);
            Assert.Equal(@"c:\WORK\p5", loaded.LastFolder);
            Assert.Single(loaded.RecentFolders, f => f.Equals(@"C:\work\p5", StringComparison.OrdinalIgnoreCase));
            loaded.Forget(@"C:\work\P5");
            Assert.DoesNotContain(loaded.RecentFolders, f => f.Equals(@"C:\work\p5", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Desktop_settings_keep_the_window_and_text_size()
        {
            using var repo = new TempRepo();
            var path = Path.Combine(repo.Root, "desktop.txt");
            var settings = DesktopSettings.Load(path);
            Assert.Null(settings.WindowBounds);
            Assert.Equal(1.0, settings.Zoom);

            settings.WindowBounds = new[] { -1910.4, 20.0, 1200.0, 800.6 };
            settings.Maximized = true;
            settings.Zoom = 1.3;
            settings.Save(path);

            var loaded = DesktopSettings.Load(path);
            Assert.Equal(new[] { -1910.0, 20.0, 1200.0, 801.0 }, loaded.WindowBounds);
            Assert.True(loaded.Maximized);
            Assert.Equal(1.3, loaded.Zoom);

            // Hand-edited or broken values fall back to the defaults.
            File.WriteAllText(path, "window=10,20,abc,400\nzoom=9\nmaximized=yes\n");
            loaded = DesktopSettings.Load(path);
            Assert.Null(loaded.WindowBounds);
            Assert.Equal(2.0, loaded.Zoom);
            Assert.False(loaded.Maximized);
            Assert.Equal(0.7, DesktopSettings.ClampZoom(0.1));
        }

        [Fact]
        public void Git_branch_from_head()
        {
            using var repo = new TempRepo();
            Assert.Null(GitInfo.Branch(repo.Root));

            repo.Write(".git/HEAD", "ref: refs/heads/feature/desktop\n");
            Assert.Equal("feature/desktop", GitInfo.Branch(repo.Root));

            repo.Write(".git/HEAD", "0123456789abcdef0123456789abcdef01234567\n");
            Assert.Equal("0123456", GitInfo.Branch(repo.Root));

            // A worktree: .git is a file that points to the real git folder.
            repo.Write("wt/.git", "gitdir: ../.git\n");
            Assert.Equal("0123456", GitInfo.Branch(repo.Path_("wt")));
        }

        [Fact]
        public void Feed_groups_streamed_text_reasoning_and_tools()
        {
            var feed = new ChatFeed();
            feed.AddUser("fix it", isPlan: true);
            feed.AppendReasoning("  ");
            feed.AppendReasoning("think");
            feed.AppendReasoning("ing");
            feed.AppendText("\n\nHel");
            feed.AppendText("lo");
            feed.AddTool("c1", "read", "→ read src/A.cs");
            feed.AppendText("Done");
            feed.CompleteTool("c1", "read", "1: line\n2: line", isError: false, null);
            feed.CompleteTool("c2", "nope", "ERROR: unknown tool", isError: true, null);

            Assert.Collection(feed.Items,
                i => Assert.True(Assert.IsType<UserItem>(i).IsPlan),
                i => Assert.Equal("thinking", Assert.IsType<ReasoningItem>(i).Text),
                i => Assert.Equal("Hello", Assert.IsType<AssistantItem>(i).Text),
                i => Assert.Equal("1: line  (+1 lines)", OnlyTool(i).ResultHint),
                i => Assert.Equal("Done", Assert.IsType<AssistantItem>(i).Text),
                i => Assert.True(OnlyTool(i).IsError));
            Assert.False(((ReasoningItem)feed.Items[1]).IsStreaming);
            Assert.DoesNotContain(feed.Items.OfType<StepsItem>().SelectMany(s => s.Steps).OfType<ToolItem>(), t => t.IsRunning);
        }

        /// <summary>The single tool call folded into <paramref name="item"/>.</summary>
        static ToolItem OnlyTool(ChatItem item) => Assert.IsType<ToolItem>(Assert.Single(Assert.IsType<StepsItem>(item).Steps));

        [Fact]
        public void Steps_fold_into_one_line_that_says_what_runs()
        {
            var feed = new ChatFeed();
            feed.AddUser("analyze", isPlan: false);
            feed.AppendReasoning("plan");
            feed.EndStreaming();
            feed.AddTool("c1", "read", "read src/A.cs");

            var steps = Assert.IsType<StepsItem>(feed.Items[1]);
            Assert.Equal("▸ 1 tool call · read src/A.cs", steps.Header);
            Assert.True(steps.IsRunning);
            Assert.False(steps.IsExpanded);

            // Between calls the model works on the next step: the line does not look finished.
            feed.CompleteTool("c1", "read", "1: class A", isError: false, null);
            Assert.Equal("▸ 1 tool call · thinking...", steps.Header);
            Assert.True(steps.IsActive);
            feed.AppendReasoning("next");
            feed.AddTool("c2", "grep", "grep Foo");
            feed.AddTool("c3", "search", "grep Bar");
            feed.CompleteTool("c2", "grep", "src/A.cs:1: Foo", isError: false, null);
            Assert.Equal("▸ 3 tool calls · grep Bar", steps.Header);
            feed.CompleteTool("c3", "search", "ERROR: bad pattern", isError: true, null);
            steps.ToggleCommand.Execute(null);
            Assert.Equal("▾ 3 tool calls · thinking...", steps.Header);

            // A notice or an answer stays outside, and ends the steps: the next call starts new ones.
            feed.AddNotice("Automatic check skipped.");
            Assert.Equal("▾ 3 tool calls: grep ×2, read · 1 failed", steps.Header);
            Assert.True(steps.HasErrors);
            Assert.False(steps.IsActive);
            Assert.Collection(steps.Steps,
                i => Assert.Equal("plan", Assert.IsType<ReasoningItem>(i).Text),
                i => Assert.Equal("c1", Assert.IsType<ToolItem>(i).Id),
                i => Assert.Equal("next", Assert.IsType<ReasoningItem>(i).Text),
                i => Assert.Equal("c2", Assert.IsType<ToolItem>(i).Id),
                i => Assert.Equal("c3", Assert.IsType<ToolItem>(i).Id));

            feed.AddTool("c4", "build", "build");
            feed.AppendText("All done.");
            Assert.Collection(feed.Items,
                i => Assert.IsType<UserItem>(i),
                i => Assert.Same(steps, i),
                i => Assert.IsType<NoticeItem>(i),
                i => Assert.Equal("c4", OnlyTool(i).Id),
                i => Assert.Equal("All done.", Assert.IsType<AssistantItem>(i).Text));

            // A task that ends with a tool call (stopped, or an error) closes its steps too.
            feed.AddTool("c5", "run_command", "$ dotnet build");
            var last = Assert.IsType<StepsItem>(feed.Items[5]);
            feed.EndRun();
            Assert.False(last.IsActive);
            Assert.Equal("▸ 1 tool call: $ dotnet build", last.Header);
        }

        [Fact]
        public void Feed_loads_a_saved_conversation()
        {
            var call = new ToolCall("c1", "read", "{\"path\":\"src/A.cs\"}");
            var history = new List<ChatMessage>
            {
                ChatMessage.System("system"),
                ChatMessage.User("summary of earlier work", MessageKind.Summary),
                ChatMessage.User("explain A"),
                ChatMessage.Assistant("", new[] { call }, reasoning: "look first"),
                ChatMessage.Tool("c1", "read", "1: class A {}"),
                ChatMessage.Assistant("A is empty."),
            };

            var feed = new ChatFeed();
            feed.LoadHistory(history, c => "read " + c.Name);

            Assert.Collection(feed.Items,
                i => Assert.IsType<NoticeItem>(i),
                i => Assert.Equal("explain A", Assert.IsType<UserItem>(i).Text),
                i =>
                {
                    var steps = Assert.IsType<StepsItem>(i);
                    Assert.Equal("▸ 1 tool call: read read", steps.Header);
                    Assert.Equal("look first", Assert.IsType<ReasoningItem>(steps.Steps[0]).Text);
                    var tool = Assert.IsType<ToolItem>(steps.Steps[1]);
                    Assert.Equal("read read", tool.Summary);
                    Assert.Equal("1: class A {}", tool.Output);
                    Assert.False(tool.IsRunning);
                },
                i => Assert.Equal("A is empty.", Assert.IsType<AssistantItem>(i).Text));
        }

        [Fact]
        public void Observer_keeps_the_order_of_events()
        {
            var feed = new ChatFeed();
            var posted = new List<Action>();
            var observer = new UiObserver(feed, posted.Add, () => null);
            var call = new ToolCall("c1", "grep", "{}");

            observer.OnReasoningDelta("plan");
            observer.OnTextDelta("Look");
            observer.OnTextDelta("ing.");
            observer.OnToolCall(call, "✱ grep Foo");
            observer.OnToolResult(call, ToolResult.Ok("src/A.cs:1: Foo"));
            observer.OnTextDelta("Found it.");
            observer.OnNotice("LLM error: timeout");

            // One drain was scheduled for the whole burst; nothing shows until the UI thread runs it.
            Assert.Single(posted);
            Assert.Empty(feed.Items);
            posted[0]();

            Assert.Collection(feed.Items,
                i => Assert.Equal("plan", Assert.IsType<ReasoningItem>(i).Text),
                i => Assert.Equal("Looking.", Assert.IsType<AssistantItem>(i).Text),
                i => Assert.Equal("src/A.cs:1: Foo", OnlyTool(i).Output),
                i => Assert.Equal("Found it.", Assert.IsType<AssistantItem>(i).Text),
                i => Assert.Equal(NoticeLevel.Error, Assert.IsType<NoticeItem>(i).Level));
        }

        [Fact]
        public async Task A_subagent_shows_what_it_does_under_its_own_call()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "a\n");
            var config = new NexaConfig();
            config.Agent.Subagent.Enabled = true;
            var feed = new ChatFeed();
            var seen = new List<string>();
            var observer = new UiObserver(feed, a =>
            {
                a();
                if (feed.Items.Count > 0 && feed.Items[0] is StepsItem s) seen.Add(s.Header + " | " + ((ToolItem)s.Steps[0]).ResultHint);
            }, () => null);
            var llm = new ScriptedLlm().ThenCall("subagent", new { task = "look" }).ThenCall("read", new { path = "a.txt" }).ThenAnswer("found");
            var session = new AgentSession();
            var context = repo.Context(config: config);
            var tools = NexaCoder.Tools.StandardTools.Create();
            var prompt = new SystemPromptBuilder(repo.Root, config, "");
            tools.Add(new NexaCoder.Core.Agent.Subagents.SubagentTool(new NexaCoder.Core.Agent.Subagents.SubagentRunner(llm, tools, prompt, session), session, config));
            llm.ThenAnswer("done");

            await new CodingAgent(llm, tools, context, prompt, session).RunAsync("go", observer, CancellationToken.None);

            Assert.Contains("▸ 1 tool call · [subagent explore] read a.txt | [subagent explore] read a.txt", seen);
            Assert.StartsWith("[subagent explore: 2 steps]", ((ToolItem)((StepsItem)feed.Items[0]).Steps[0]).ResultHint);
            Assert.DoesNotContain(feed.Items, i => i is NoticeItem n && n.Text.Contains("[subagent"));
        }

        /// <summary>A server on this machine that answers every chat request with the next of the given texts.</summary>
        sealed class LocalServer : IDisposable
        {
            readonly System.Net.HttpListener _listener;

            public LocalServer(params string[] answers)
            {
                // Another program or test may take the free port before the listener does: then the next one.
                for (int attempt = 0; ; attempt++)
                {
                    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                    probe.Start();
                    int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                    probe.Stop();
                    Url = $"http://localhost:{port}/v1";
                    _listener = new System.Net.HttpListener();
                    _listener.Prefixes.Add($"http://localhost:{port}/");
                    try
                    {
                        _listener.Start();
                        break;
                    }
                    catch (System.Net.HttpListenerException) when (attempt < 20)
                    {
                    }
                }

                _ = Task.Run(async () =>
                {
                    int next = 0;
                    while (_listener.IsListening)
                    {
                        var c = await _listener.GetContextAsync();
                        var json = c.Request.HttpMethod == "GET"
                            ? "{\"data\":[{\"id\":\"m\"}]}"
                            : "{\"choices\":[{\"message\":{\"content\":\"" + answers[Math.Min(next++, answers.Length - 1)] + "\"},\"finish_reason\":\"stop\"}]}";
                        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                        c.Response.ContentType = "application/json";
                        c.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        c.Response.Close();
                    }
                });
            }

            public string Url { get; }

            public void Dispose() => _listener.Close();
        }

        [Fact]
        public async Task A_goal_shows_over_the_prompt_while_it_runs()
        {
            using var repo = new TempRepo();
            using var server = new LocalServer("Done.", "BLOCKED: which file?");
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"agent\": { \"typeMapChars\": 0 } }");
            var seen = new List<string>();
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.GoalText)) seen.Add(model.GoalText);
            };
            await model.OpenFolderAsync(repo.Root);
            await model.ExecuteCommandAsync("/goal Write it --check file a.txt");

            Assert.Equal(new[] { "Write it (round 1/5)", "Write it (round 2/5, last check: file a.txt failed)", "", "" }, seen);
            Assert.False(model.HasGoal);
            Assert.Contains("Blocked: which file?", model.Feed.Items.OfType<NoticeItem>().Last().Text);

            await model.ExecuteCommandAsync("/goal undo");
            Assert.StartsWith("Took back the goal", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            await model.ExecuteCommandAsync("/goal Look");
            Assert.Contains("at least one check", model.Feed.Items.OfType<NoticeItem>().Last().Text);
        }

        [Fact]
        public async Task Another_folder_is_opened_and_stays_for_a_new_session()
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            repo.Write("nexacoder.json", "{ \"agent\": { \"typeMapChars\": 0 } }");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json")) { PickFolder = () => other.Root };
            string Last() => model.Feed.Items.OfType<NoticeItem>().Last().Text;
            await model.OpenFolderAsync(repo.Root);

            await model.ExecuteCommandAsync("/add-dir"); // asks for the folder
            Assert.Contains("is open too", Last());
            await model.ExecuteCommandAsync("/new"); // goes on in the background
            for (int i = 0; i < 1000 && model.IsBusy; i++) await Task.Delay(10);
            await model.ExecuteCommandAsync("/status");
            Assert.Contains("Also open: " + PathUtil.Normalize(other.Root), Last());

            model.PickFolder = () => null;
            await model.ExecuteCommandAsync("/add-dir");
            Assert.StartsWith("Also open: ", Last());
            await model.ExecuteCommandAsync("/add-dir remove " + other.Root);
            await model.ExecuteCommandAsync("/status");
            Assert.DoesNotContain("Also open", Last());
        }

        [Theory]
        [InlineData("src/A.cs", "@src/A.cs")]
        [InlineData("C:/My Docs/주문.xlsx", "@\"C:/My Docs/주문.xlsx\"")]
        [InlineData("it's.txt", "@\"it's.txt\"")]
        public void A_file_is_named_as_the_prompt_reads_it(string path, string typed)
        {
            Assert.Equal(typed, FileMentions.For(path));
            Assert.Equal(path, Assert.Single(Mentions.Find("look at " + typed + " please")).Text);
        }

        [Theory]
        [InlineData("", 0, "@a.cs @b.cs |")]
        [InlineData("fix", 3, "fix @a.cs @b.cs |")]
        [InlineData("fix  now", 4, "fix @a.cs @b.cs| now")]
        [InlineData("fix now", 4, "fix @a.cs @b.cs |now")]
        public void Files_go_in_at_the_caret(string text, int caret, string expected)
        {
            var (result, end) = FileMentions.Insert(text, caret, new[] { "@a.cs", "@b.cs" });
            Assert.Equal(expected, result.Insert(end, "|"));
        }

        [Fact]
        public async Task A_file_path_can_start_a_request_without_an_open_project()
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            using var server = new LocalServer("Done.");
            repo.Write("file-requests/nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"permissions\": [{\"action\":\"external_directory\",\"path\":\"**\",\"effect\":\"allow\"}] }");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            model.Prompt = other.Write("notes.txt", "hello") + " 읽어줘";
            await model.SubmitAsync();
            Assert.Equal(repo.Path_("file-requests"), model.Root);
            var attachment = Assert.Single(model.Feed.Items.OfType<UserItem>().Single().Attachments);
            Assert.False(attachment.IsError, attachment.Detail);
            model.Dispose();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task An_excel_file_can_be_attached_from_the_home_screen(bool drop)
        {
            using var settings = new TempRepo();
            using var files = new TempRepo();
            using var server = new LocalServer("Done.");
            settings.Write("file-requests/nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"autoApprove\": false }");
            var book = ExcelTests.Book(files, "주문 내역.xlsx", "", ("Orders",
                "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\"><v>123</v></c></row></sheetData></worksheet>"));
            using var model = new MainViewModel(a => a(), new DesktopSettings(), settings.Path_("desktop.json"));
            Assert.True(model.AttachCommand.CanExecute(null));
            model.Prompt = "요약해줘";
            model.PromptCaret = model.Prompt.Length;
            if (drop) await model.DropAsync(new[] { book });
            else await model.AttachFilesAsync(new[] { book });
            Assert.Equal(settings.Path_("file-requests"), model.Root);
            Assert.StartsWith("요약해줘 ", model.Prompt);
            Assert.Equal(PathUtil.ToSlash(book), Assert.Single(Mentions.Find(model.Prompt)).Text);
            await model.SubmitAsync();
            var file = Assert.Single(model.Feed.Items.OfType<UserItem>().Single().Attachments);
            Assert.False(file.IsError, file.Detail);
            Assert.DoesNotContain(model.Feed.Items, item => item is PermissionItem);
        }

        [Fact]
        public async Task Dropped_files_go_into_the_request_and_a_folder_is_opened()
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            using var server = new LocalServer("Done.");
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"agent\": { \"typeMapChars\": 0 } }");
            repo.Write("src/A.cs", "class A { }\n");
            var note = other.Write("my notes.txt", "remember the milk\n");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));

            await model.DropAsync(new[] { repo.Root });
            Assert.Equal(repo.Root, model.Root);

            int caret = -1;
            model.PromptCaretRequested += c => caret = c;
            model.Prompt = "Explain";
            model.PromptCaret = 7;
            await model.DropAsync(new[] { repo.Path_("src/A.cs"), note, repo.Path_("gone.txt") });
            Assert.Equal("Explain @src/A.cs " + FileMentions.For(PathUtil.ToSlash(note)) + " ", model.Prompt);
            Assert.Equal(model.Prompt.Length, caret);
            Assert.Empty(model.Suggestions);

            // Already there: not twice.
            await model.DropAsync(new[] { note });
            Assert.Equal(2, Mentions.Find(model.Prompt).Count);

            // The file outside the repository was chosen by hand: it is read without a question.
            await model.SubmitAsync();
            var sent = model.Feed.Items.OfType<UserItem>().Single().Attachments;
            Assert.Equal(new[] { "src/A.cs", PathUtil.ToSlash(note) }, sent.Select(f => f.Path));
            Assert.DoesNotContain(model.Feed.Items, i => i is PermissionItem);

            // Eleven files: a request takes ten.
            var many = Enumerable.Range(1, 11).Select(n => repo.Write($"f{n}.txt", "x\n")).ToList();
            await model.DropAsync(many);
            Assert.Equal(Mentions.MaxPerRequest, Mentions.Find(model.Prompt).Count);
            Assert.Contains("1 was left out", model.Feed.Items.OfType<NoticeItem>().Last().Text);

            await model.DropAsync(new[] { other.Root });
            Assert.Equal(other.Root, model.Root);
        }

        [Fact]
        public void A_picture_on_the_clipboard_is_read_as_png()
        {
            var pixels = new byte[4 * 4 * 4]; // transparent throughout, as many programs leave it
            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(4, 4, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 16);
            var data = new System.Windows.DataObject();
            Assert.Null(ClipboardPicture.From(data));
            data.SetData(System.Windows.DataFormats.Bitmap, bitmap);
            var png = ClipboardPicture.From(data)!;
            using (var picture = new System.Drawing.Bitmap(new MemoryStream(png)))
            {
                Assert.Equal((4, 4, 255), (picture.Width, picture.Height, picture.GetPixel(1, 1).A));
            }

            // The file itself when it is offered, unless it is something else.
            var file = png.Concat(new byte[] { 1 }).ToArray();
            data.SetData("PNG", new MemoryStream(file));
            Assert.Equal(file, ClipboardPicture.From(data));
            data.SetData("PNG", new MemoryStream(new byte[] { 1, 2, 3, 4, 5 }));
            Assert.Equal(png, ClipboardPicture.From(data));
        }

        [Fact]
        public async Task A_pasted_picture_is_saved_attached_and_shown()
        {
            using var repo = new TempRepo();
            using var server = new LocalServer("A number.");
            string Settings(string more) => "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\"" + more + " }, \"agent\": { \"typeMapChars\": 0 } }";
            repo.Write("nexacoder.json", Settings(""));
            var png = ImageFile.WithText("42").Data;
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            model.AttachPicture(png);
            Assert.Equal("", model.Prompt);
            await model.OpenFolderAsync(repo.Root);

            // Said at once, not only after the request was sent.
            model.AttachPicture(png);
            Assert.Contains("m is not known to see pictures", model.Feed.Items.OfType<NoticeItem>().Last().Text);

            repo.Write("nexacoder.json", Settings(", \"vision\": true"));
            await model.ReloadAsync();
            model.Prompt = "";
            model.AttachPicture(png);
            model.AttachPicture(png);
            Assert.Equal(3, Directory.GetFiles(repo.Path_(".nexacoder/pasted"), "*.png").Length);
            Assert.Matches(@"^@\.nexacoder/pasted/\d{8}-\d{6}(-\d)?\.png @\.nexacoder/pasted/\d{8}-\d{6}(-\d)?\.png $", model.Prompt);

            await model.SubmitAsync();
            var chips = model.Feed.Items.OfType<UserItem>().Single().Attachments;
            Assert.Equal(2, chips.Count);
            Assert.All(chips, c => Assert.Equal(("448x224", true, false), (c.Detail, c.IsPicture, c.IsError)));
            Assert.Equal(224, Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(chips[0].Preview).PixelHeight);
            Assert.Null(new AttachmentChip(new AttachedFile("gone.png", "gone.png", "1x1", null), repo.Root).Preview);
            Assert.False(new AttachmentChip(new AttachedFile("a.cs", "a.cs", "1 line", null), repo.Root).IsPicture);
        }

        [Fact]
        public async Task Observer_shows_the_diff_of_an_edit()
        {
            using var repo = new TempRepo();
            repo.Write("src/A.cs", "class A\n{\n}\n");
            var context = repo.Context();
            var feed = new ChatFeed();
            var observer = new UiObserver(feed, a => a(), () => context);
            var call = new ToolCall("e1", "edit", "{\"path\":\"src/A.cs\",\"old\":\"{\\n}\",\"new\":\"{\\n    int x;\\n}\"}");

            observer.OnToolCall(call, "← edit src/A.cs");
            repo.Write("src/A.cs", "class A\n{\n    int x;\n}\n");
            observer.OnToolResult(call, ToolResult.Ok("edited"));
            await Task.Yield();

            var tool = OnlyTool(Assert.Single(feed.Items));
            Assert.True(tool.HasDiff);
            var added = Assert.Single(tool.Diff, r => r.Kind == DiffLineKind.Added);
            Assert.Equal(("    int x;", "3"), (added.Text, added.NewNumber));
        }

        [Fact]
        public async Task Approval_answers_reach_the_agent()
        {
            var feed = new ChatFeed();
            PermissionItem? shown = null;
            feed.PermissionAdded += item => shown = item;
            var observer = new UiObserver(feed, a => a(), () => null);

            var preview = "--- a/src/A.cs\n+++ b/src/A.cs\n@@ -1,1 +1,1 @@\n-old\n+new\n";
            var ask = observer.AskAsync(new PermissionRequest("edit", "src/A.cs", "Edit src/A.cs", preview), CancellationToken.None);
            Assert.NotNull(shown);
            Assert.Same(shown, feed.PendingPermission);
            Assert.Equal(2, shown!.Diff.Count(r => r.Kind is DiffLineKind.Added or DiffLineKind.Removed));
            shown.Feedback = "  use a property  ";
            shown.RejectCommand.Execute(null);

            var decision = await ask;
            Assert.Equal(ApprovalAnswer.No, decision.Answer);
            Assert.Equal("use a property", decision.Feedback);
            Assert.Equal(PermissionState.Rejected, shown.State);
            Assert.Null(feed.PendingPermission);
            Assert.Contains("use a property", shown.ResultText);

            // Answering twice changes nothing.
            shown.AllowCommand.Execute(null);
            Assert.Equal(PermissionState.Rejected, shown.State);

            var always = observer.AskAsync(new PermissionRequest(PermissionEngine.CommandAction, "dotnet test", "Run dotnet test", null), CancellationToken.None);
            feed.PendingPermission!.Feedback = "ignored when allowing";
            feed.PendingPermission!.AlwaysCommand.Execute(null);
            Assert.Equal(new ApprovalDecision(ApprovalAnswer.Always, null), await always);
        }

        [Fact]
        public async Task A_stopped_task_expires_its_approval()
        {
            var feed = new ChatFeed();
            var observer = new UiObserver(feed, a => a(), () => null);
            using var cts = new CancellationTokenSource();

            var ask = observer.AskAsync(new PermissionRequest("write", "b.txt", "Create b.txt", null), cts.Token);
            var item = feed.PendingPermission!;
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask);
            Assert.Equal(PermissionState.Expired, item.State);
            Assert.Null(feed.PendingPermission);
        }

        [Fact]
        public void Picker_filters_and_moves()
        {
            var chosen = new List<string>();
            var entries = new[] { "New session", "Open folder", "Show sessions" }
                .Select(t => new PickerEntry(t, "", "", () => chosen.Add(t)))
                .ToList();
            var picker = new PickerViewModel("Commands", "Search", entries, e => e.Run());

            Assert.Equal(3, picker.Visible.Count);
            picker.Query = "sess";
            Assert.Equal(new[] { "New session", "Show sessions" }, picker.Visible.Select(e => e.Title));
            picker.Move(5);
            picker.Choose();
            picker.Query = "show NEW";
            Assert.True(picker.IsEmpty);
            picker.Choose();

            Assert.Equal(new[] { "Show sessions" }, chosen);
        }
    }
}
