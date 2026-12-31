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
        public async Task Live_auto_approve_updates_the_actual_permission_card_without_saving_an_always_grant()
        {
            var feed = new ChatFeed();
            var observer = new UiObserver(feed, a => a(), () => null);
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), observer, false);
            using var stop = new CancellationTokenSource(Patience.Long);
            var waiting = engine.RequestAsync(new PermissionRequest("edit", "a.txt", "Edit", null), stop.Token);
            var card = feed.PendingPermission!;
            Assert.NotNull(card);
            engine.AutoApprove = true;
            Assert.True((await waiting).Allowed);
            Assert.Equal(PermissionState.AllowedAutomatically, card.State);
            Assert.Empty(engine.Approvals);

            var protectedWaiting = engine.RequestAsync(new PermissionRequest("edit", ".env", "Edit protected file", null), stop.Token);
            var protectedCard = feed.PendingPermission!;
            Assert.NotNull(protectedCard);
            Assert.False(protectedCard.CanAlways);
            Assert.Contains("Protected", protectedCard.ApprovalReason);
            Assert.False(protectedWaiting.IsCompleted);
            protectedCard.RejectCommand.Execute(null);
            Assert.False((await protectedWaiting).Allowed);
        }

        [Fact]
        public async Task Sidebar_auto_approve_survives_same_folder_reload_but_not_switching_project()
        {
            using var repo=new TempRepo();
            using var server=new LocalServer("Done.");
            string cfg="{\"llm\":{\"baseUrl\":\""+server.Url+"\",\"model\":\"m\",\"toolMode\":\"text\"},\"autoApprove\":false}";
            repo.Write("one/nexacoder.json",cfg);repo.Write("two/nexacoder.json",cfg);
            using var model=new MainViewModel(a=>a(),new DesktopSettings(),repo.Path_("desktop.json"));
            await model.OpenFolderAsync(repo.Path_("one"));
            model.AutoApprove=true;
            Assert.True(model.AutoApprove);
            Assert.Contains("Raw commands",model.AutoApproveScopeText);
            await model.ExecuteCommandAsync("/reload");
            Assert.True(model.AutoApprove);
            await model.OpenFolderAsync(repo.Path_("two"));
            Assert.False(model.AutoApprove);
        }

        [Fact]
        public async Task Sidebar_auto_approve_releases_the_visible_edit_prompt_and_writes_the_file()
        {
            using var repo=new TempRepo();
            string tool = "<tool_call>\n{\"name\":\"write\",\"arguments\":{\"path\":\"src/approved.txt\",\"content\":\"safe\"}}\n</tool_call>";
            using var server=new LocalServer(tool.Replace("\\","\\\\").Replace("\"","\\\"").Replace("\n","\\n"),"Done.");
            repo.Write("nexacoder.json","{\"llm\":{\"baseUrl\":\""+server.Url+"\",\"model\":\"m\",\"toolMode\":\"text\"},\"agent\":{\"typeMapChars\":0},\"build\":{\"verify\":\"off\"},\"autoApprove\":false}");
            using var model=new MainViewModel(a=>a(),new DesktopSettings(),repo.Path_("desktop.json"));
            await model.OpenFolderAsync(repo.Root);
            model.AutoApprove=false;
            model.Prompt="Write the file";
            var running=model.SubmitAsync();
            try
            {
                for(int i=0;i<200&&model.Feed.PendingPermission is null;i++)await Task.Delay(20);
                var item=model.Feed.PendingPermission;
                Assert.NotNull(item);
                Assert.Equal("edit",item!.Request.Action);
                model.AutoApprove=true;
                Assert.Same(running,await Task.WhenAny(running,Task.Delay(Patience.Long)));
                await running;
                Assert.Null(model.Feed.PendingPermission);
                Assert.Equal(PermissionState.AllowedAutomatically,item.State);
                Assert.Equal("safe",File.ReadAllText(repo.Path_("src/approved.txt")));
            }
            finally{if(!running.IsCompleted){model.Stop();await running;}}
        }


        [Fact]
        public async Task The_file_list_is_searched_in_the_background_and_a_key_takes_the_match_of_what_is_typed()
        {
            using var repo = new TempRepo();
            using var server = new LocalServer("Done.");
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"agent\": { \"typeMapChars\": 0 } }");
            foreach (var name in new[] { "Order", "OrderLine", "Origin", "Main" }) repo.Write("src/" + name + ".cs", "class A { }\n");
            // The app does this on its window's thread. Here the search changes the list from its own, also while the test reads it.
            var oneAtATime = new object();
            var model = new MainViewModel(a => { lock (oneAtATime) a(); }, new DesktopSettings(), repo.Path_("desktop.json")) { SearchedAtOnce = -1 };
            await model.OpenFolderAsync(repo.Root);
            string Shown()
            {
                lock (oneAtATime) return string.Join(" ", model.Suggestions.Select(s => s.Usage));
            }

            async Task Wait(Func<bool> until)
            {
                for (int i = 0; i < 200 && !until(); i++) await Task.Delay(25);
                Assert.True(until(), Shown());
            }

            void Type(string text)
            {
                lock (oneAtATime)
                {
                    model.Prompt = text;
                    model.PromptCaret = text.Length;
                }
            }

            Type("see @");
            await Wait(() => model.Suggestions.Count == 6); // and the two .json files
            Assert.Equal("", model.FilesNote);
            Type("see @or");
            await Wait(() => Shown() == "Order.cs Origin.cs OrderLine.cs nexacoder.json"); // the last: an o, and later an r

            // The one chosen stays while the same text is completed.
            model.MoveSuggestion(1);
            Assert.Equal("Origin.cs", model.SelectedSuggestion!.Usage);
            model.Prompt = "see @or now";
            await Task.Delay(100);
            Assert.Equal("Origin.cs", model.SelectedSuggestion!.Usage);

            // Enter before the search is done: the match of "orderl", not the old list's.
            Type("see @orderl");
            model.FinishSuggestions();
            Assert.Equal("OrderLine.cs", Shown());
            Assert.True(model.AcceptSuggestion(run: true));
            Assert.Equal("see @src/OrderLine.cs ", model.Prompt);
            Assert.Empty(model.Suggestions);

            // Closed with esc: it stays closed until something else is typed.
            Type("see @mai");
            model.FinishSuggestions();
            Assert.Equal("Main.cs", Shown());
            model.DismissSuggestions();
            Assert.Empty(model.Suggestions);
            Type("see @main");
            await Wait(() => Shown() == "Main.cs");
        }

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

        [Fact]
        public void Slash_commands_suggest_and_split()
        {
            Assert.Equal(SlashCommands.All.Count, SlashCommands.Suggest("/").Count);
            Assert.Equal(new[] { "/undo" }, SlashCommands.Suggest("/un").Select(c => c.Name));
            Assert.Empty(SlashCommands.Suggest("/undo now"));

            // Typed with the Korean input method on, also with a syllable that is not finished.
            Assert.Equal(new[] { "/mcp" }, SlashCommands.Suggest("/ㅡ체").Select(c => c.Name));
            Assert.Contains("/mcp", SlashCommands.Suggest("/ㅡ").Select(c => c.Name));
            Assert.Equal(("/mcp", "restart plc"), SlashCommands.Split("/ㅡ체 restart plc"));
            Assert.Equal(("/new", ""), SlashCommands.Split("/ㅜㄷㅈ"));
            Assert.Equal(("/안녕", ""), SlashCommands.Split("/안녕"));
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
        internal sealed class LocalServer : IDisposable
        {
            readonly System.Net.HttpListener _listener;

            public LocalServer(params string[] answers)
            {
                _listener = LocalPort.Listen(out var url);
                Url = url + "v1";

                _ = Task.Run(async () =>
                {
                    int next = 0;
                    while (_listener.IsListening)
                    {
                        var c = await _listener.GetContextAsync();
                        if (c.Request.HttpMethod != "GET" && BeforePost is not null) await BeforePost(next);
                        var answer = c.Request.HttpMethod == "GET" ? "" : answers[Math.Min(next++, answers.Length - 1)];
                        bool refused = answer.StartsWith("400 ", StringComparison.Ordinal);
                        if (refused) c.Response.StatusCode = 400;
                        var json = c.Request.HttpMethod == "GET"
                            ? "{\"data\":[{\"id\":\"m\"}]}"
                            : refused ? "{\"error\":{\"message\":\"" + answer.Substring(4) + "\"}}"
                            : "{\"choices\":[{\"message\":{\"content\":\"" + answer + "\"},\"finish_reason\":\"stop\"}]}";
                        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                        c.Response.ContentType = "application/json";
                        c.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        c.Response.Close();
                    }
                });
            }

            public string Url { get; }
            public Func<int, Task>? BeforePost { get; set; }

            public void Dispose() => _listener.Close();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Queued_requests_only_run_after_success(bool blankFailure)
        {
            using var repo = new TempRepo();
            using var server = blankFailure
                ? new LocalServer("", "", "", "Second answer.")
                : new LocalServer("First answer.", "Second answer.");
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.BeforePost = async index =>
            {
                if (index != 0) return;
                entered.TrySetResult(true);
                await Task.WhenAny(release.Task, Task.Delay(Patience.Long));
            };
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"agent\": { \"typeMapChars\": 0 } }");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            await model.OpenFolderAsync(repo.Root);
            model.Prompt = "Explain the first question.";
            var first = model.SubmitAsync();
            try
            {
                Assert.Same(entered.Task, await Task.WhenAny(entered.Task, Task.Delay(Patience.Long)));
                model.Prompt = "Explain the second question.";
                await model.SubmitAsync();
                Assert.True(model.HasQueue);
            }
            finally { release.TrySetResult(true); }
            Assert.Same(first, await Task.WhenAny(first, Task.Delay(Patience.Long)));
            await first;
            Assert.False(model.HasQueue);
            Assert.Equal(blankFailure ? 1 : 2, model.Feed.Items.OfType<UserItem>().Count());
            Assert.Equal(blankFailure ? "Explain the second question." : "", model.Prompt);
        }
        [Fact]
        public async Task Desktop_persistent_goal_command_requires_explicit_checks_and_shows_the_budget()
        {
            using var repo = new TempRepo();
            using var server = new LocalServer("Done.");
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"agent\": { \"typeMapChars\": 0, \"goal\": { \"judge\": \"off\" } } }");
            repo.Write("a.txt", "ready");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            await model.OpenFolderAsync(repo.Root);
            await model.ExecuteCommandAsync("/goal --persistent Inspect without checks");
            Assert.Contains("explicit --check", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            await model.ExecuteCommandAsync("/goal --persistent Inspect --check file a.txt has ready");
            var notice = model.Feed.Items.OfType<NoticeItem>().Last().Text;
            Assert.Contains("Done.", notice);
            Assert.Contains("Persistent budget:", notice);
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
        public async Task A_modified_file_is_reverted_from_the_list_and_put_back()
        {
            using var repo = new TempRepo();
            string Write(string path) => ("<tool_call>\n{\"name\": \"write\", \"arguments\": {\"path\": \"" + path + "\", \"content\": \"new\\n\"}}\n</tool_call>")
                .Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
            using var server = new LocalServer(Write("src/A.txt"), Write("src/B.txt"), "Done.");
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\", \"toolMode\": \"text\" }, \"agent\": { \"typeMapChars\": 0 }, \"build\": { \"verify\": \"off\" } }");
            var asked = new List<string>();
            var answer = true;
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"))
            {
                Confirm = (_, text) =>
                {
                    asked.Add(text);
                    return answer;
                },
            };
            await model.OpenFolderAsync(repo.Root);
            await model.ExecuteCommandAsync("/revert src/A.txt");
            NoticeItem Notice() => model.Feed.Items.OfType<NoticeItem>().Last();
            Assert.Equal("No files changed in this session yet.", Notice().Text);

            model.AutoApprove = true;
            model.Prompt = "Write two files";
            await model.SubmitAsync();
            async Task<string> List(int count)
            {
                for (int i = 0; i < 100 && model.ChangedFiles.Count != count; i++) await Task.Delay(20);
                return string.Join(" ", model.ChangedFiles.Select(f => f.Status + f.Path.Replace('\\', '/')));
            }
            Assert.Equal("Asrc/A.txt Asrc/B.txt", await List(2));
            Assert.Contains("delete this file", model.ChangedFiles[0].RevertTip);

            model.ChangedFiles[0].RevertCommand.Execute(null);
            Assert.False(System.IO.File.Exists(repo.Path_("src/A.txt")));
            Assert.True(System.IO.File.Exists(repo.Path_("src/B.txt")));
            Assert.Equal("Asrc/B.txt", await List(1));
            Assert.Empty(asked);
            Assert.StartsWith("Took back the changes to src", Notice().Text);

            var back = Notice().ActionCommand!;
            back.Execute(null);
            Assert.True(System.IO.File.Exists(repo.Path_("src/A.txt")));
            Assert.Equal("Asrc/A.txt Asrc/B.txt", await List(2));
            Assert.False(back.CanExecute(null));

            await model.ExecuteCommandAsync("/revert .txt");
            Assert.StartsWith("'.txt' matches 2 files. Which one?", Notice().Text);
            answer = false;
            model.RevertAllCommand.Execute(null);
            Assert.Contains("Undo all of these?", Assert.Single(asked));
            Assert.Equal("Nothing changed.", Notice().Text);
            answer = true;
            await model.ExecuteCommandAsync("/revert all");
            Assert.False(System.IO.File.Exists(repo.Path_("src/A.txt")) || System.IO.File.Exists(repo.Path_("src/B.txt")));
            Assert.Equal("", await List(0));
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
            var before = model.SessionId;
            await model.ExecuteCommandAsync("/new"); // goes on in the background
            for (int i = 0; i < 1000 && (model.IsBusy || model.SessionId == before); i++) await Task.Delay(10);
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

        [Theory]
        [InlineData("drop")]
        [InlineData("pick")]
        [InlineData("command")]
        [InlineData("path")]
        public async Task A_file_can_be_asked_about_before_a_project_is_open(string way)
        {
            using var home = new TempRepo();
            using var other = new TempRepo();
            using var server = new LocalServer("Done.");
            home.Write("file-requests/nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" } }");
            var book = ExcelTests.Book(other, "주문 내역.xlsx", "", ("Orders", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\"><v>123</v></c></row></sheetData></worksheet>"));
            var settings = new DesktopSettings();
            using var model = new MainViewModel(a => a(), settings, home.Path_("desktop.txt")) { PickFiles = () => new[] { book } };
            Assert.False(model.OpensFolder(new[] { book }));
            Assert.True(model.AttachCommand.CanExecute(null));
            model.Prompt = "요약해줘";
            model.PromptCaret = 4;
            if (way == "drop") await model.DropAsync(new[] { book });
            else if (way == "pick") model.AttachCommand.Execute(null);
            else if (way == "command")
            {
                model.Prompt = "/attach " + book;
                await model.SubmitAsync();
            }
            else model.Prompt = book + " 요약해줘";

            await McpClientTests.WaitUntil(() => model.Prompt.Contains("주문 내역.xlsx") && !model.IsBusy);
            if (way is "drop" or "pick") Assert.Equal("요약해줘 @\"" + PathUtil.ToSlash(book) + "\" ", model.Prompt);
            await model.SubmitAsync();
            var file = Assert.Single(model.Feed.Items.OfType<UserItem>().Single().Attachments);
            Assert.False(file.IsError, file.Detail);
            Assert.DoesNotContain(model.Feed.Items, i => i is PermissionItem);

            // In a folder of its own, which is no project to come back to; nothing is written next to the file.
            Assert.Equal(home.Path_("file-requests"), model.Root);
            Assert.Empty(settings.RecentFolders);
            Assert.Equal(new[] { book }, Directory.GetFileSystemEntries(other.Root));
        }

        [Fact]
        public async Task A_picture_can_be_pasted_before_a_project_is_open()
        {
            using var home = new TempRepo();
            home.Write("file-requests/nexacoder.json", "{ \"llm\": { \"baseUrl\": \"http://127.0.0.1:9/v1\", \"model\": \"m\", \"vision\": true } }");
            using var model = new MainViewModel(a => a(), new DesktopSettings(), home.Path_("desktop.txt"));
            await model.AttachPictureAsync(ImageFile.WithText("42").Data);
            Assert.StartsWith("@.nexacoder/pasted/", model.Prompt);

            // What names no file is no reason to open anything.
            using var fresh = new MainViewModel(a => a(), new DesktopSettings(), home.Path_("desktop.txt"));
            fresh.Prompt = "hello";
            await fresh.SubmitAsync();
            await fresh.AttachFilesAsync(new[] { home.Path_("gone.xlsx") });
            Assert.False(fresh.HasFolder);
            Assert.Equal("hello", fresh.Prompt);
            Assert.Contains("Open a project folder first", fresh.Feed.Items.OfType<NoticeItem>().Last().Text);
        }

        [Theory]
        [InlineData("// 이 주석 다듬어 줘", false)]
        [InlineData("/// <summary>설명</summary>", false)]
        [InlineData("/* 여러 줄\n주석 */\nint x = 1;", false)]
        [InlineData("hello", false)]
        [InlineData("/help", true)]
        [InlineData("/unknown", true)]
        [InlineData("/diff src/A.cs", true)]
        public void Code_that_begins_with_a_comment_is_no_command(string input, bool command)
        {
            Assert.Equal(command, NexaCoder.Core.Text.PromptInput.IsSlashCommand(input));
        }

        [Fact]
        public void Empty_rows_of_a_table_are_left_out()
        {
            var table = MarkdownParser.ParseTable("| A | B |\n|---|---|\n| | |\n| 1 | |\n| | |");
            Assert.Equal(new[] { "1", "" }, Assert.Single(table!.Rows));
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

            // Nothing is open yet: a project file opens its folder.
            await model.DropAsync(new[] { repo.Write("Shop.csproj", "<Project />") });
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
        public async Task The_mcp_command_shows_the_servers_and_starts_and_stops_them()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = pc.Path_("NexaCoder/dist");
            Directory.CreateDirectory(app);
            Directory.CreateDirectory(pc.Path_("NexaEmulator"));
            File.Copy(McpStdioTests.Server.Value, pc.Path_("NexaEmulator/NexaEmulator.Console.exe"));
            repo.Write("sim/emulator.yaml", "devices:\n  - name: PLC1\n    mapFile: PLC1.csv\n");
            using var server = new LocalServer("Done."); // one that answers: a notice that it does not could come in between
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" } }");
            using var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json")) { ProgramFolder = app };
            await model.OpenFolderAsync(repo.Root);

            // The sidebar includes missing and non-applicable built-ins; nothing was started.
            var side = Assert.Single(model.McpServers.Where(s => s.Name == "plc"));
            Assert.Equal(4, model.McpServers.Count);
            var missing = Assert.Single(model.McpServers.Where(s => s.Name == "secs"));
            Assert.True(missing.IsMissing);
            Assert.False(missing.CanStart);
            var absent = Assert.Single(model.McpServers.Where(s => s.Name == "svn"));
            Assert.Equal("not applicable", absent.State);
            Assert.False(absent.CanStart);
            Assert.False(absent.StartCommand.CanExecute(null));
            Assert.Contains("current project", side.Target);
            Assert.Contains("emulator.yaml", side.Target);
            Assert.Equal("0 connected / 4 shown", model.McpSidebarSummary);
            Assert.Equal(("plc", "starts when needed", "", true, false), (side.Name, side.State, side.Detail, side.CanStart, side.CanStop));

            model.McpDetailsCommand.Execute(null);
            await McpClientTests.WaitUntil(() => model.Feed.Items.Last() is McpStatusItem);
            var card = Assert.IsType<McpStatusItem>(model.Feed.Items.Last());
            Assert.Equal(new[] { "plc", "secs" }, card.Servers.Select(s => s.Name));
            Assert.Equal("1 starts when needed, 1 not available", card.Summary);
            Assert.Contains("NexaSimulator was not found", card.Servers[1].Detail);
            Assert.False(card.Servers[1].CanStart);

            // Its button; the card and the sidebar follow.
            card.Servers[0].StartCommand.Execute(null);
            await McpClientTests.WaitUntil(() => side.IsConnected && side.Detail != ""); // the last of its values: they change one after the other
            Assert.Equal(("connected", "2 tools", "2 tools  show"), (side.State, side.Detail, side.ToolsText));
            Assert.Equal(new[] { "echo", "crash" }, side.Tools.Select(t => t.Name));
            Assert.Equal("1 connected, 1 not available", card.Summary);
            Assert.Equal("1 connected / 4 shown", model.McpSidebarSummary);

            // Shown once; with a name something is done.
            await model.ExecuteCommandAsync("/mcp stop PLC");
            Assert.Same(card, Assert.Single(model.Feed.Items.OfType<McpStatusItem>()));
            Assert.Same(card, model.Feed.Items.Last());
            Assert.Equal(("stopped", ""), (side.State, side.ToolsText));
            await model.ExecuteCommandAsync("/mcp restart plc");
            Assert.True(side.IsConnected);
            await Assert.ThrowsAnyAsync<Exception>(() => side.Server!.CallAsync("crash", new System.Text.Json.Nodes.JsonObject(), CancellationToken.None));
            await McpClientTests.WaitUntil(() => !side.Server!.IsConnected);
            model.RefreshMcpTransportStatus();
            Assert.False(side.IsConnected);
            Assert.True(side.IsProblem);
            Assert.Equal("disconnected", side.SidebarState);
            Assert.True(side.CanStop);
            Assert.Empty(side.Tools);
            Assert.Equal("0 connected / 4 shown", model.McpSidebarSummary);
            Assert.Equal("1 ended, starts again when it is called, 1 not available", card.Summary);
            await model.ExecuteCommandAsync("/mcp restart plc");
            Assert.True(side.IsConnected);
            await model.ExecuteCommandAsync("/mcp restart nothing");
            Assert.Contains("start|stop|restart <name>", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            Assert.Contains("plc, secs", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            await model.ExecuteCommandAsync("/mcp stop plc"); // its program is deleted with the folder
        }

        [Fact]
        public async Task Built_in_svn_is_visible_in_desktop_mcp_card_and_removed_on_project_switch()
        {
            using var pc = new TempRepo();
            using var svn = new TempRepo();
            using var other = new TempRepo();
            svn.Write(".svn/wc.db", "fixture");
            var settings = "{\"llm\":{\"baseUrl\":\"http://127.0.0.1:9/v1\",\"model\":\"m\"},\"simulators\":{\"enabled\":false}}";
            svn.Write("nexacoder.json", settings);
            other.Write("nexacoder.json", settings);
            var app = pc.Path_("app");
            Directory.CreateDirectory(app); // no CLI host in this incomplete distribution
            using var model = new MainViewModel(a => a(), new DesktopSettings(), pc.Path_("desktop.json")) { ProgramFolder = app };
            await model.OpenFolderAsync(svn.Root);
            await model.ExecuteCommandAsync("/mcp");
            var entry = Assert.Single(Assert.IsType<McpStatusItem>(model.Feed.Items.Last()).Servers);
            Assert.Equal("svn", entry.Name);
            Assert.Contains("nexacoder.exe", entry.Detail);
            Assert.Same(entry, Assert.Single(model.McpServers.Where(s => s.Name == "svn")));
            Assert.Equal("off in the settings", model.McpServers.Single(s => s.Name == "plc").State);
            Assert.False(entry.CanStart);
            await model.OpenFolderAsync(other.Root);
            await model.ExecuteCommandAsync("/mcp");
            Assert.Empty(Assert.IsType<McpStatusItem>(model.Feed.Items.Last()).Servers);
            Assert.Equal("not applicable", model.McpServers.Single(s => s.Name == "svn").State);
            Assert.All(model.McpServers, s => Assert.False(s.CanStart));
        }
        [Fact]
        public async Task Sidebar_does_not_duplicate_explicit_aliases_or_start_disabled_servers()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{\"llm\":{\"baseUrl\":\"http://127.0.0.1:9/v1\",\"model\":\"m\"},\"simulators\":{\"enabled\":false},\"mcpServers\":{\"eqp\":{\"command\":\"NexaSimulator.Console.exe\",\"enabled\":false},\"my-svn\":{\"command\":\"nexacoder.exe\",\"args\":[\"svn-mcp\"],\"enabled\":false}}}");
            using var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            Assert.Contains("Open a project", model.McpSidebarSummary);
            await model.OpenFolderAsync(repo.Root);
            Assert.Equal(new[] { "eqp", "my-svn", "plc", "testbench" }, model.McpServers.Select(s => s.Name));
            Assert.All(model.McpServers.Where(s => s.Name != "testbench"), s => Assert.Equal("disabled", s.SidebarState));
            Assert.Equal("not installed", model.McpServers.Single(s => s.Name == "testbench").SidebarState);
            Assert.All(model.McpServers, s => Assert.False(s.IsConnected));
            Assert.False(model.McpServers.Single(s => s.Name == "plc").StartCommand.CanExecute(null));
        }

        [Fact]
        public async Task Without_servers_the_mcp_command_says_how_to_add_one()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"http://127.0.0.1:9/v1\", \"model\": \"m\" }, \"simulators\": { \"enabled\": false } }");
            using var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            await model.ExecuteCommandAsync("/mcp");
            Assert.Empty(model.Feed.Items.OfType<McpStatusItem>());
            await model.OpenFolderAsync(repo.Root);
            model.Prompt = "/ㅡ체";
            await model.SubmitAsync();
            var card = Assert.IsType<McpStatusItem>(model.Feed.Items.Last());
            Assert.Equal(("none", 4), (card.Summary, model.McpServers.Count));
            Assert.All(model.McpServers, s => Assert.False(s.CanStart));
            Assert.Contains("mcpServers", card.Hint);
        }

        [Fact]
        public async Task Pictures_in_the_prompt_are_shown_and_the_model_is_tried()
        {
            using var repo = new TempRepo();
            using var server = new LocalServer("4711", "Two pictures.", "400 image input is not supported");
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "\", \"model\": \"m\" }, \"agent\": { \"typeMapChars\": 0 } }");
            var png = ImageFile.WithText("42").Data;
            File.WriteAllBytes(repo.Path_("my shot.png"), png);
            File.WriteAllBytes(repo.Path_("b.webp"), png); // read by what is in it, not by its name
            var settings = new DesktopSettings();
            var model = new MainViewModel(a => a(), settings, repo.Path_("desktop.json")) { PictureNumber = () => "4711" };
            await model.OpenFolderAsync(repo.Root);

            model.Prompt = "What is wrong in @README.md?";
            Assert.Empty(model.PromptPictures);
            model.Prompt = "What is wrong here? ";
            model.PromptCaret = model.Prompt.Length;
            model.Attach(new[] { repo.Path_("my shot.png"), repo.Path_("b.webp") });
            Assert.Equal("What is wrong here? @\"my shot.png\" @.nexacoder/pasted/b.png ", model.Prompt);
            Assert.Equal(new[] { "my shot.png", "b.png" }, model.PromptPictures.Select(p => p.Name));
            Assert.Equal(160, Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(model.PromptPictures[0].Preview).PixelHeight);

            // It sees them: no note, and that is kept for the next start.
            await McpClientTests.WaitUntil(() => settings.SeeingModels.Contains("m") && model.PictureNote.Length == 0);
            Assert.Contains("m", DesktopSettings.Load(repo.Path_("desktop.json")).SeeingModels);

            // Typing more keeps them; the × takes one out, and undoing the text brings it back.
            var first = model.PromptPictures[0];
            var whole = model.Prompt;
            model.Prompt += "Look closely.";
            Assert.Same(first, model.PromptPictures[0]);
            first.RemoveCommand.Execute(null);
            Assert.Equal("What is wrong here? @.nexacoder/pasted/b.png Look closely.", model.Prompt);
            Assert.Equal("b.png", Assert.Single(model.PromptPictures).Name);
            model.Prompt = whole;
            Assert.Equal(2, model.PromptPictures.Count);

            await model.SubmitAsync();
            Assert.Empty(model.PromptPictures);
            var chips = model.Feed.Items.OfType<UserItem>().Single().Attachments;
            Assert.All(chips, c => Assert.False(c.IsError));

            // The server runs another model under this name now: what was found is forgotten.
            model.Prompt = "And @\"my shot.png\"?";
            await model.SubmitAsync();
            Assert.Empty(settings.SeeingModels);
        }

        [Fact]
        public async Task A_file_that_is_no_picture_is_not_attached_as_one()
        {
            using var repo = new TempRepo();
            repo.Write("a.webp", "text");
            var model = new MainViewModel(a => a(), new DesktopSettings(), repo.Path_("desktop.json"));
            await model.OpenFolderAsync(repo.Root);
            model.Attach(new[] { repo.Path_("a.webp") });
            Assert.Equal("", model.Prompt);
            Assert.Contains("a.webp cannot be read as a picture on this PC", model.Feed.Items.OfType<NoticeItem>().Last().Text);
            Assert.Null(Thumbnail.Read(repo.Path_("gone.png"), 100));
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
            await model.OpenFolderAsync(repo.Root);

            // Tried at once, not only when the request is sent.
            await model.AttachPictureAsync(png);
            await McpClientTests.WaitUntil(() => model.HasPictureProblem);
            Assert.StartsWith("Not sent: m does not see pictures: the number in a test picture was not in its answer (A number.)", model.PictureNote);
            Assert.True(model.CanTryPictures);

            repo.Write("nexacoder.json", Settings(", \"vision\": true"));
            await model.ReloadAsync();
            model.Prompt = "";
            await model.AttachPictureAsync(png);
            await model.AttachPictureAsync(png);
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
                .Select(t => new PickerEntry("", t, "", "", () => chosen.Add(t)))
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
