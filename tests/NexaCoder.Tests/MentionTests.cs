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
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.Text;
using NexaCoder.Desktop.ViewModels;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Files named with @ in a request: found, read, sent before the request, and completed in the desktop prompt.</summary>
    public class MentionTests
    {
        sealed class Recorder : NullAgentObserver
        {
            public List<AttachedFile> Files { get; } = new();
            public List<ToolResult> Results { get; } = new();
            public override void OnAttachments(IReadOnlyList<AttachedFile> files) => Files.AddRange(files);
            public override void OnToolResult(ToolCall call, ToolResult result) => Results.Add(result);
        }

        [Fact]
        public async Task A_file_the_user_handed_over_is_read_without_asking_but_not_changed()
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            var file = other.Write("orders.txt", "one\n");

            // Nobody can be asked: what needs a question is refused.
            var context = repo.Context(autoApprove: false, config: new NexaConfig { DefaultPermissions = { ["external_read"] = PermissionEffect.Ask } });
            Assert.NotNull(await context.AuthorizeAsync("read", file, "Read", null, CancellationToken.None));
            context.HandOver(file);
            Assert.Null(await context.AuthorizeAsync("read", file, "Read", null, CancellationToken.None));
            Assert.NotNull(await context.AuthorizeAsync("edit", file, "Edit", null, CancellationToken.None));
            Assert.NotNull(await context.AuthorizeAsync("read", other.Path_("other.txt"), "Read", null, CancellationToken.None));

            // Secrets are still asked about, and a rule that denies the place still holds.
            var secret = other.Write(".env", "KEY=1\n");
            context.HandOver(secret);
            Assert.NotNull(await context.AuthorizeAsync("read", secret, "Read", null, CancellationToken.None));
            var denied = repo.Context(autoApprove: false, rules: new[] { new PermissionRule("external_directory", "**", PermissionEffect.Deny) });
            denied.HandOver(file);
            Assert.Contains("blocked", await denied.AuthorizeAsync("read", file, "Read", null, CancellationToken.None));
        }

        [Theory]
        [InlineData("{0}\\주문 내역.txt를 요약해 줘", "주문 내역.txt")]
        [InlineData("\"{0}\\주문 내역.txt\" 요약해 줘", "주문 내역.txt")]
        [InlineData("이 파일 읽고 정리해 줘: {0}\\주문 내역.txt.", "주문 내역.txt")]
        [InlineData("compare {0}\\a.txt with {0}\\sub\\b.txt, please", "a.txt|sub\\b.txt")]
        [InlineData("{0}/a.txt와 {0}/sub/b.txt 비교해 줘", "a.txt|sub/b.txt")]
        [InlineData("{0}\\a.txt:2-3 설명해 줘", "a.txt:2-3")]
        [InlineData("{0}\\a.txt: 요약해 줘", "a.txt")]
        [InlineData("{0}\\sub 폴더에 뭐가 있는지 봐 줘", "sub")]
        [InlineData("{0}\\a.txt", "a.txt")]
        [InlineData("@\"{0}\\a.txt\" 읽어 줘", "a.txt")]
        [InlineData("{0}\\없는 파일.txt 읽어 줘", "")]
        [InlineData("{0}\\sub\\gone.txt 읽어 줘", "")]
        [InlineData("{0}\\sub folder\\b.txt 읽어 줘", "")]
        [InlineData("이 파일 지워 줘: {0}\\a.txt", "")]
        [InlineData("분석해 줘\n   at A.B() in {0}\\a.txt:line 5", "")]
        [InlineData("분석해 줘\n{0}\\a.txt(12,5): error CS1002", "")]
        [InlineData("```\n{0}\\a.txt\n``` 설명해 줘", "")]
        [InlineData("file:///{0}/a.txt 열어 줘", "")]
        [InlineData("http://example.com/a.txt 읽어 줘", "")]
        public void A_pasted_path_counts_as_an_attached_file(string request, string expected)
        {
            using var other = new TempRepo();
            other.Write("a.txt", "a");
            other.Write("sub/b.txt", "b");
            other.Write("주문 내역.txt", "c");
            var found = Mentions.ForRequest(request.Replace("{0}", other.Root)).Select(m => m.Text.Substring(other.Root.Length + 1));
            Assert.Equal(expected, string.Join("|", found));
        }

        [Fact]
        public async Task A_file_whose_path_was_pasted_is_sent_with_the_request()
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            var path = other.Write("자료 폴더/문서.txt", "remember the milk");
            var observer = new Recorder();
            var llm = new ScriptedLlm().ThenAnswer("done").ThenAnswer("done");
            await CreateAgent(repo, llm).RunAsync(path + " 읽어 줘", observer, CancellationToken.None);
            Assert.Equal(PathUtil.ToSlash(path), Assert.Single(observer.Files).Path);
            Assert.Contains(llm.Requests[0].Messages, m => m.Kind == MessageKind.Attachment && m.Content!.Contains("remember the milk"));

            // A rule that closes the place holds for it too.
            var config = new NexaConfig();
            config.Permissions.Add(new PermissionRule("external_directory", "**", PermissionEffect.Deny));
            observer = new Recorder();
            await CreateAgent(repo, llm, config).RunAsync($"read \"{path}\"", observer, CancellationToken.None);
            Assert.Contains("blocked", Assert.Single(observer.Files).Error);
            Assert.DoesNotContain(llm.Requests[1].Messages, m => m.Content?.Contains("remember the milk") == true);
        }

        static CodingAgent CreateAgent(TempRepo repo, ILlmClient llm, NexaConfig? config = null)
        {
            config ??= new NexaConfig();
            var context = repo.Context(config: config);
            var prompt = new SystemPromptBuilder(repo.Root, config, ProjectScanner.BuildContext(repo.Root, context.Walker));
            return new CodingAgent(llm, StandardTools.Create(), context, prompt);
        }

        [Fact]
        public void Finds_mentions_but_not_mail_addresses_or_code()
        {
            var found = Mentions.Find("Fix @src/A.cs and @B.cs, not me@example.com, `@C.cs` or\n```\n@D.cs\n```\n(@E.cs) @\"My Docs/F G.txt\"");

            Assert.Equal(new[] { "src/A.cs", "B.cs,", "E.cs)", "My Docs/F G.txt" }, found.Select(m => m.Text));
            Assert.True(found[3].Quoted);
            Assert.Empty(Mentions.Find("no mentions here"));
        }

        [Fact]
        public void A_mention_may_end_in_a_particle_punctuation_or_a_line_range()
        {
            MentionTarget[] Of(string text) => Mentions.Find(text)[0].Candidates().ToArray();

            Assert.Contains(new MentionTarget("src/A.cs"), Of("@src/A.cs를 고쳐줘"));
            Assert.Contains(new MentionTarget("B.cs"), Of("(@B.cs)."));
            Assert.Contains(new MentionTarget("src/A.cs", 10, 40), Of("@src/A.cs:10-40"));
            Assert.Contains(new MentionTarget("src/A.cs", 7), Of("see @src/A.cs:7, please"));
            Assert.Equal("src/A.cs:10-40", Of("@src/A.cs:10-40")[0].Path);

            Assert.False(Mentions.Find("@Override")[0].LooksLikePath);
            Assert.True(Mentions.Find("@A.cs에서")[0].LooksLikePath);
            Assert.True(Mentions.Find("@src/x")[0].LooksLikePath);
        }

        [Fact]
        public async Task Named_files_go_before_the_request_and_may_be_edited_at_once()
        {
            using var repo = new TempRepo();
            repo.Write("src/Calc.cs", "class Calc\n{\n}");
            repo.Write("docs/readme.md", "# Hi");
            var llm = new ScriptedLlm()
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "class Calc", new_string = "public class Calc" })
                .ThenAnswer("Done.");
            var agent = CreateAgent(repo, llm);
            var observer = new Recorder();
            const string request = "make @src/Calc.cs public, see @readme.md를, not @Override or @src/Nope.cs";

            var result = await agent.RunAsync(request, observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            var messages = llm.Requests[0].Messages;
            Assert.Equal(request, messages[messages.Count - 1].Content);
            var attached = messages[messages.Count - 2];
            Assert.Equal(Roles.User, attached.Role);
            Assert.Equal(MessageKind.Attachment, attached.Kind);
            Assert.StartsWith(Mentions.MessageHeader, attached.Content);
            Assert.Contains("<file path=\"src/Calc.cs\">\nsrc/Calc.cs (lines 1-3 of 3)\n    1| class Calc", attached.Content);
            Assert.Contains("<file path=\"docs/readme.md\">", attached.Content);

            // What the window shows: two files sent, one that looked like a path and was not found; @Override is a word.
            Assert.Equal(new[] { "src/Calc.cs", "docs/readme.md", "src/Nope.cs" }, observer.Files.Select(f => f.Path));
            Assert.Equal("3 lines", observer.Files[0].Summary);
            Assert.Equal("1 line", observer.Files[1].Summary);
            Assert.Equal("not found", observer.Files[2].Error);
            Assert.Equal(new[] { "src/Calc.cs", "docs/readme.md" }, Mentions.ReadMessage(attached.Content).Select(f => f.Path));

            // Attached counts as read: the edit needs no read first.
            Assert.All(observer.Results, r => Assert.False(r.IsError, r.Output));
            Assert.Contains("public class Calc", repo.Read("src/Calc.cs"));
        }

        [Fact]
        public async Task Line_ranges_bare_names_and_names_shared_by_several_files()
        {
            using var repo = new TempRepo();
            repo.Write("src/A/Same.cs", "class A {}");
            repo.Write("src/B/Same.cs", "class B {}");
            repo.Write("src/Long.cs", string.Join("\n", Enumerable.Range(1, 50).Select(i => "line" + i)));
            repo.Write("src/Unique.cs", "class Unique {}");
            var llm = new ScriptedLlm().ThenAnswer("ok");
            var observer = new Recorder();

            await CreateAgent(repo, llm).RunAsync("@Same.cs, @src/Long.cs:10-12 @Unique.cs", observer, CancellationToken.None);

            Assert.Contains("several files have this name", observer.Files[0].Error);
            Assert.Equal("Same.cs", observer.Files[0].Path);
            Assert.Equal("lines 10-12 of 50", observer.Files[1].Summary);
            Assert.Equal("src/Unique.cs", observer.Files[2].Path);
            var attached = llm.Requests[0].Messages[llm.Requests[0].Messages.Count - 2].Content!;
            Assert.Contains("   10| line10", attached);
            Assert.Contains("   12| line12", attached);
            Assert.DoesNotContain("    9| line9", attached);
        }

        [Fact]
        public async Task Attached_files_are_cut_to_fit_the_context_window()
        {
            using var repo = new TempRepo();
            repo.Write("src/Big.cs", string.Join("\n", Enumerable.Range(1, 280).Select(i => $"// line {i} of a file that is long enough to need cutting")));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 4096;
            config.Llm.MaxOutputTokens = 1024;
            var llm = new ScriptedLlm().ThenAnswer("ok");
            var observer = new Recorder();

            await CreateAgent(repo, llm, config).RunAsync("@src/Big.cs", observer, CancellationToken.None);

            Assert.EndsWith("cut to fit the context window", observer.Files[0].Summary);
            var attached = llm.Requests[0].Messages[llm.Requests[0].Messages.Count - 2].Content!;
            Assert.Matches(@"the rest was not attached, to save context; read it with offset=\d+\.", attached);
            Assert.True(TokenEstimator.Estimate(attached) < 1024, TokenEstimator.Estimate(attached).ToString());
        }

        [Fact]
        public void Old_attachments_are_pruned_like_old_tool_output()
        {
            var session = new AgentSession();
            var big = Mentions.MessageHeader + "\n\n<file path=\"src/Big.cs\">\nsrc/Big.cs (lines 1-300 of 300)\n" + new string('x', 40_000) + "\n</file>";
            session.History.Add(ChatMessage.User(big, MessageKind.Attachment));
            session.History.Add(ChatMessage.User("explain @src/Big.cs"));
            session.History.Add(ChatMessage.Assistant("It is big."));
            session.History.Add(ChatMessage.User("and now?"));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;

            ContextPruner.Prune(session, config, fixedTokens: 0, NullAgentObserver.Instance, force: true);

            Assert.True(session.History[0].Pruned);
            Assert.Equal(Mentions.PrunedMarker(big), session.History[0].Content);
            Assert.Contains("src/Big.cs", session.History[0].Content);
        }

        [Fact]
        public void A_saved_conversation_shows_the_files_under_their_request()
        {
            var feed = new ChatFeed();
            var attached = Mentions.MessageHeader + "\n\n<file path=\"src/A.cs\">\nsrc/A.cs (lines 1-12 of 12)\n    1| x\n</file>";

            feed.LoadHistory(new[] { ChatMessage.User(attached, MessageKind.Attachment), ChatMessage.User("explain @src/A.cs") }, c => c.Name);

            var request = Assert.Single(feed.Items.OfType<UserItem>());
            var chip = Assert.Single(request.Attachments);
            Assert.Equal("src/A.cs", chip.Path);
            Assert.Equal("12 lines", chip.Detail);
            Assert.False(chip.IsError);
        }

        // ---- completing @ in the desktop prompt -------------------------------------------

        static readonly DateTime Old = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        static List<FileEntry> Entries() => new()
        {
            new FileEntry("src/Services/OrderService.cs", false, Old),
            new FileEntry("src/Orders/Order.cs", false, Old.AddDays(3)),
            new FileEntry("tests/OrderServiceTests.cs", false, Old),
            new FileEntry("src/Models/PurchaseOrder.cs", false, Old.AddDays(1)),
            new FileEntry("docs/order-notes.md", false, Old),
            new FileEntry("README.md", false, Old.AddDays(2)),
            new FileEntry("src", true, Old),
            new FileEntry("src/Services", true, Old),
            new FileEntry("src/Orders", true, Old),
            new FileEntry("src/Models", true, Old),
        };

        [Fact]
        public void The_mention_being_typed_is_found_at_the_caret()
        {
            var token = FileMentions.TokenAt("fix @src/Ord", 12)!;
            Assert.Equal(4, token.Start);
            Assert.Equal(12, token.End);
            Assert.Equal("src/Ord", token.Query);

            var middle = FileMentions.TokenAt("see @src/Order more", 8)!;
            Assert.Equal("src", middle.Query);
            Assert.Equal(14, middle.End);

            var quoted = FileMentions.TokenAt("@\"My Docs/F", 11)!;
            Assert.True(quoted.Quoted);
            Assert.Equal("My Docs/F", quoted.Query);

            Assert.Equal("", FileMentions.TokenAt("@", 1)!.Query);
            Assert.Null(FileMentions.TokenAt("me@x.com", 8));
            Assert.Null(FileMentions.TokenAt("a @b c", 6));
            Assert.Null(FileMentions.TokenAt("@a\nb", 4));
        }

        [Fact]
        public void Matches_rank_names_first_then_paths_then_letters_in_order()
        {
            var entries = Entries();
            string[] Rank(string query) => new FileSearch(entries).Find(query).Select(e => e.Path).ToArray();

            Assert.Equal(
                new[] { "src/Orders/Order.cs", "docs/order-notes.md", "src/Services/OrderService.cs", "tests/OrderServiceTests.cs", "src/Orders", "src/Models/PurchaseOrder.cs" },
                Rank("order"));
            Assert.Equal("src/Services/OrderService.cs", Rank("osvc")[0]);
            Assert.Equal(new[] { "src/Services/OrderService.cs" }, Rank("services/ord"));
            Assert.Equal(new[] { "src/Models", "src/Orders", "src/Services" }, Rank("src/").Take(3));

            // Nothing typed yet: the files changed last.
            Assert.Equal(new[] { "src/Orders/Order.cs", "README.md", "src/Models/PurchaseOrder.cs" }, Rank("").Take(3));
        }

        [Fact]
        public void A_search_that_goes_on_from_the_last_one_finds_what_a_new_one_finds()
        {
            var words = new[] { "Order", "Service", "View", "Model", "Main", "Repository", "주문", "Test", "Data" };
            var random = new Random(7);
            string Word() => words[random.Next(words.Length)];
            var entries = Enumerable.Range(0, 1200)
                .Select(i => new FileEntry($"src/{Word()}s/{Word()}{Word()}{i % 40}.cs", isDirectory: i % 9 == 0, Old.AddMinutes(random.Next(5000)))).ToList();
            var search = new FileSearch(entries);
            foreach (var typed in new[] { "", "o", "or", "ord", "ORDs", "ord", "or", "", "s", "sr", "src/", "src/o", "src\\orders/m", "src/", "주", "주문s", "zzz", "zzzz", "./src/v", "m" })
            {
                var expected = new FileSearch(entries).Find(typed);
                Assert.Equal(expected, search.Find(typed));
                Assert.Equal(0, search.Work(typed)); // known now
            }

            // Each letter more looks only at what matched before.
            search.Find("ord");
            int left = search.Work("orde");
            Assert.InRange(left, 1, entries.Count / 2);
            Assert.Equal(entries.Count, search.Work("x"));
            Assert.Throws<OperationCanceledException>(() => search.Find("view", new System.Threading.CancellationToken(canceled: true)));
        }

        [Fact]
        public void Completing_puts_the_path_after_the_at()
        {
            var entries = Entries();
            var order = entries[1];
            var services = entries[7];

            var (text, caret) = FileMentions.Complete("fix @Ord", FileMentions.TokenAt("fix @Ord", 8)!, order);
            Assert.Equal("fix @src/Orders/Order.cs ", text);
            Assert.Equal(text.Length, caret);

            (text, caret) = FileMentions.Complete("fix @Ord please", FileMentions.TokenAt("fix @Ord please", 8)!, order);
            Assert.Equal("fix @src/Orders/Order.cs please", text);
            Assert.Equal("fix @src/Orders/Order.cs ".Length, caret);

            (text, caret) = FileMentions.Complete("@ser", FileMentions.TokenAt("@ser", 4)!, services);
            Assert.Equal("@src/Services/", text);
            Assert.Equal(text.Length, caret);

            (text, _) = FileMentions.Complete("@a", FileMentions.TokenAt("@a", 2)!, new FileEntry("My Docs/a b.txt", false, Old));
            Assert.Equal("@\"My Docs/a b.txt\" ", text);

            Assert.True(FileMentions.IsComplete(order, "src/Orders/Order.cs"));
            Assert.False(FileMentions.IsComplete(order, "src/Orders/Ord"));
        }

        [Fact]
        public void The_file_list_honors_gitignore_and_holds_the_folders()
        {
            using var repo = new TempRepo();
            repo.Write(".gitignore", "out/\n");
            repo.Write("src/App/Program.cs", "class P {}");
            repo.Write("out/Built.cs", "class B {}");

            var entries = FileMentions.Scan(new NexaCoder.Core.Files.FileWalker(repo.Root), repo.Root);

            Assert.Contains(entries, e => e.Path == "src/App/Program.cs" && !e.IsDirectory && e.Name == "Program.cs" && e.Folder == "src/App");
            Assert.Contains(entries, e => e.Path == "src/App" && e.IsDirectory);
            Assert.Contains(entries, e => e.Path == "src" && e.IsDirectory);
            Assert.DoesNotContain(entries, e => e.Path.StartsWith("out", StringComparison.Ordinal));
        }
    }
}
