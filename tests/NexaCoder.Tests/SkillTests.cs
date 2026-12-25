using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class SkillTests
    {
        const string Wpf = "<Project><ItemGroup><Reference Include=\"PresentationFramework\" /></ItemGroup></Project>";
        const string Forms = "<Project><ItemGroup><Reference Include=\"System.Windows.Forms\" /></ItemGroup></Project>";

        static NexaConfig Config(int window = 8192, string skills = "on")
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            config.Agent.Skills = skills;
            return config;
        }

        static SkillNote? For(TempRepo repo, string request, NexaConfig? config = null) =>
            new Skills(repo.Root, repo.Context().Walker).For(request, config ?? Config(), _ => false);

        [Fact]
        public void The_built_in_skills_can_be_read()
        {
            Assert.Equal(new[] { "csharp", "winforms", "wpf" }, Skills.BuiltIn.Select(s => s.Name));
            foreach (var skill in Skills.BuiltIn)
            {
                Assert.NotEmpty(skill.Description);
                Assert.True(skill.Intro.Length <= 700, $"{skill.Name}: {skill.Intro.Length}");
                Assert.All(skill.Sections, s =>
                {
                    // With the lines that always go with the skill, a part has to fit into what a small window gets.
                    Assert.True(skill.Intro.Length + s.Text.Length <= 1500, $"{skill.Name}, {s.Title}: {skill.Intro.Length} + {s.Text.Length}");
                    Assert.True(s.Words.Count >= 3, $"{skill.Name}, {s.Title} has too few words");
                    Assert.All(s.Text.Split('\n'), line => Assert.StartsWith("- ", line));
                });
                Assert.True(skill.Intro.Length + skill.Sections.Sum(s => s.Text.Length) <= 6000, skill.Name);
            }
        }

        [Theory]
        [InlineData("WPF 창의 목록 높이를 고쳐 주세요", "wpf (Layout)")]
        [InlineData("MainWindow.xaml에 검색 칸을 추가해 주세요", "wpf (Search and filter)")]
        [InlineData("윈폼의 버튼을 오른쪽 아래에 붙여 주세요. 크기도 바꿔 주세요", "winforms (Layout)")]
        [InlineData("WPF 창에서 바뀐 주문의 줄을 굵은 글씨로 보여 주세요", "wpf (Triggers and visibility, Change notification)")]
        [InlineData("Make Inventory thread-safe", "csharp (Threads)")]
        [InlineData("가격표를 CSV로 내보내는 메서드를 추가해 주세요", "csharp (Files and CSV, Numbers, dates and culture)")]
        [InlineData("WPF 창에 찾는 칸을 추가하고 합계도 갱신해 주세요. 버튼도 필요합니다", "wpf (Change notification, Search and filter)")]
        [InlineData("WPF 창의 목표를 바꿔 주세요. 검색은 그대로 두세요", "wpf (Search and filter)")] // not "표를" and "색"
        [InlineData("Add the threading note to latest", null)] // not "thread" and "test"
        [InlineData("Rename Total to Sum", null)]
        [InlineData("멀티스레드에서 써도 안전하게 바꿔 주세요", "csharp (Threads)")]
        [InlineData("독일 PC에서 1.5가 15로 읽힙니다. 고쳐 주세요", "csharp (Numbers, dates and culture)")]
        [InlineData("WPF 창의 버튼 간격을 맞춰 주세요", "wpf (Layout, Commands and buttons)")] // no word of a change, but no question either
        [InlineData("WPF 창의 높이는 어디서 정해지나요?", null)] // no change is asked for
        [InlineData("스레드 문제가 있나요? 코드는 고치지 마세요", null)]
        public void The_parts_that_fit_the_request_are_given(string request, string? from)
        {
            using var repo = new TempRepo();
            repo.Write("Wpf/Wpf.csproj", Wpf);
            repo.Write("Forms/Forms.csproj", Forms);
            Assert.Equal(from, For(repo, request)?.From.Aggregate((a, b) => a + "; " + b));
        }

        [Fact]
        public void Without_the_name_the_kind_of_window_in_the_repository_tells()
        {
            const string Request = "창을 줄이면 목록이 밀려나지 않게 배치를 고쳐 주세요";
            using var repo = new TempRepo();
            Assert.Null(For(repo, Request));
            repo.Write("Wpf/Wpf.csproj", Wpf);
            Assert.Equal(new[] { "wpf (Layout)" }, For(repo, Request)!.From);
            repo.Write("Forms/Forms.csproj", Forms);
            Assert.Null(For(repo, Request)); // could be either: the first file tells
        }

        [Theory]
        [InlineData("설비의 이벤트 신호가 켜지면 응답을 켜는 워크플로우를 추가해 주세요", null)]
        [InlineData("테스트를 추가해 주세요", null)]
        [InlineData("이벤트를 구독하는 C# 코드를 추가해 주세요", "csharp (Events and disposal)")]
        [InlineData("이벤트를 받는 클래스를 추가해 주세요", "csharp (Events and disposal, New files in .NET Framework 4.x)")]
        public void The_rules_for_code_are_not_for_a_folder_without_any(string request, string? from)
        {
            using var repo = new TempRepo();
            repo.Write("workflows/LINE/ack.workflow", "{}");
            repo.Write("README.md", "");
            Assert.Equal(from, For(repo, request)?.From.Single());
        }

        [Fact]
        public void An_empty_folder_and_one_with_code_get_the_rules_for_code()
        {
            const string Request = "이벤트 신호가 켜지면 응답을 켜게 해 주세요";
            using var repo = new TempRepo();
            Assert.Equal("csharp (Events and disposal)", For(repo, Request)!.From.Single());
            repo.Write("map.xml", "<map />");
            Assert.Null(For(repo, Request));
            repo.Write("src/Relay.cs", "class Relay { }");
            Assert.Equal("csharp (Events and disposal)", For(repo, Request)!.From.Single());
        }

        [Fact]
        public void What_fits_best_comes_first()
        {
            using var repo = new TempRepo();
            repo.Write("A/A.csproj", Wpf);
            Assert.Equal("csharp (Collections and LINQ)", For(repo, "고객별로 묶어서 합계를 구하는 메서드를 추가해 주세요")!.From[0]);
        }

        [Fact]
        public void The_name_of_a_window_tells_its_kind()
        {
            using var repo = new TempRepo();
            repo.Write("A/A.csproj", Wpf);
            repo.Write("A/MainWindow.xaml", "<Window />");
            repo.Write("A/Both.xaml", "<Window />");
            repo.Write("B/B.csproj", Forms);
            repo.Write("B/MainForm.cs", "");
            repo.Write("B/MainForm.Designer.cs", "");
            repo.Write("B/Both.Designer.cs", "");
            Assert.Equal("winforms (Layout)", For(repo, "MainForm의 크기를 바꿔 주세요")!.From.Single());
            Assert.Equal("wpf (Layout)", For(repo, "MainWindow의 크기를 바꿔 주세요")!.From.Single());
            Assert.Null(For(repo, "Both의 크기를 바꿔 주세요"));
        }

        const string Pdf = "---\nname: report-pdf\ndescription: 보고서를 PDF로 내보낼 때 사용합니다. Use when exporting reports or invoices.\n---\nMargins are 20 mm.\n";
        const string Tables = "---\nname: db-migration\ndescription: Use this skill when the user changes a database table, adds a column or writes a migration script.\n---\nScripts have numbers.\n";

        [Theory]
        [InlineData("보고서를 PDF로 내보내는 기능을 추가해 주세요", "report-pdf")]
        [InlineData("청구서를 pdf 파일로 저장하게 해 주세요", "report-pdf")]
        [InlineData("월말 보고서를 내보내는 버튼이 필요해요. 추가해 주세요", "report-pdf")]
        [InlineData("Add a method that exports the invoices", "report-pdf")]
        [InlineData("Add a column to the orders table", "db-migration")]
        [InlineData("db-migration 스킬로 열을 추가해 주세요", "db-migration")]
        [InlineData("Add a new class to the project and use it", null)] // every request has these words
        [InlineData("Add a column for the total", null)] // one word is not enough
        [InlineData("보고서 이름을 바꿔 주세요", null)]
        [InlineData("주문 취소 기능을 추가해 주세요", null)]
        public void A_skill_of_another_agent_is_found_by_its_description(string request, string? name)
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/report-pdf/SKILL.md", Pdf);
            repo.Write(".agents/skills/db-migration/SKILL.md", Tables);
            Assert.Equal(name, For(repo, request)?.From.FirstOrDefault(f => f is "report-pdf" or "db-migration"));
        }

        [Fact]
        public void A_large_window_gets_the_whole_skill()
        {
            using var repo = new TempRepo();
            var small = For(repo, "WPF 창의 높이를 고쳐 주세요")!;
            var large = For(repo, "WPF 창의 높이를 고쳐 주세요", Config(65536))!;
            Assert.InRange(small.Text.Length, 500, 1700);
            Assert.DoesNotContain("InitializeComponent", small.Text);
            Assert.Contains("InitializeComponent", large.Text);
            Assert.StartsWith("What to watch for in this kind of code.", small.Text);
            Assert.True(large.Text.IndexOf("[wpf, Layout]", StringComparison.Ordinal) < large.Text.IndexOf("[wpf, Search and filter]", StringComparison.Ordinal)); // what fits best first
        }

        [Fact]
        public void Skills_can_be_turned_off_or_named()
        {
            using var repo = new TempRepo();
            const string Request = "WPF 창에서 스레드 문제를 고쳐 주세요";
            Assert.Equal(2, For(repo, Request, Config(65536))!.From.Count);
            Assert.Equal(new[] { "csharp (Threads)" }, For(repo, Request, Config(65536, "csharp"))!.From);
            Assert.Null(For(repo, Request, Config(skills: "off")));
        }

        [Fact]
        public void Own_skills_are_added_and_replace_built_in_ones()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/plc/SKILL.md", "---\nname: plc\nwords: [PLC, 설비 통신]\n---\n- Addresses go into PlcMap.cs.\n\n## Reconnect (재연결, timeout)\n- Drop the old values.\n");
            repo.Write(".agents/skills/wpf/SKILL.md", "---\nname: wpf\ndescription: ours\n---\nUse OurButton.\n");
            repo.Write(".agents/skills/empty/SKILL.md", "---\nname: empty\n---\n");
            Assert.Equal("What to watch for in this kind of code. Leave out what does not apply; the request itself comes first:\n[plc]\n- Addresses go into PlcMap.cs.\nMore of plc, to open with the tool skill (name and part): Reconnect.", For(repo, "PLC 주소를 추가해줘")!.Text);
            Assert.Equal(new[] { "plc (Reconnect)" }, For(repo, "PLC 재연결을 고쳐줘")!.From);
            Assert.EndsWith("[wpf]\nUse OurButton.", For(repo, "WPF 버튼을 추가해줘")!.Text);
            Assert.Equal(new[] { "plc", "wpf", "csharp", "winforms" }, new Skills(repo.Root, repo.Context().Walker).Read().Select(s => s.Name));
        }

        [Fact]
        public void The_list_says_where_each_skill_is_from()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/plc/SKILL.md", "---\ndescription: PLC code\nwords: PLC\n---\n- Addresses go into PlcMap.cs.\n");
            var skills = new Skills(repo.Root, repo.Context().Walker);
            var text = skills.Describe(Config(skills: "plc, wpf"));
            Assert.Contains("(agent.skills: plc, wpf):\n  plc: PLC code\n      " + repo.Path_(".agents/skills/plc/SKILL.md"), text);
            Assert.Contains("\n  csharp (not used): ", text);
            Assert.Contains("\n  wpf: WPF windows: XAML with the C# behind it\n      Search and filter, ", text);
            Assert.Contains("\n      comes with NexaCoder", text);
            Assert.StartsWith("Skills are off (agent.skills):\n  plc: PLC code", skills.Describe(Config(skills: "off")));
        }

        [Fact]
        public async Task A_skill_goes_with_the_request_or_under_the_first_file_and_only_once()
        {
            using var repo = new TempRepo();
            repo.Write("Wpf/Wpf.csproj", Wpf);
            repo.Write("Wpf/A.xaml", "<Window />\n");
            repo.Write("Wpf/B.xaml", "<Window />\n");
            var config = Config();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "Wpf/A.xaml" }).ThenCall("read", new { path = "Wpf/B.xaml" }).ThenAnswer("Done.")
                .ThenAnswer("Done.").ThenAnswer("Done.");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")) { Skills = new Skills(repo.Root, context.Walker) };

            await agent.RunAsync("Change the title", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(0, context.Stats[AgentStats.RequestSkill]);
            Assert.Equal(1, context.Stats[AgentStats.FileSkill]);
            Assert.Contains("[note] What to watch for in this kind of code", llm.Requests[1].Messages.Last().Content);
            Assert.DoesNotContain("What to watch for", llm.Requests[2].Messages.Last().Content);

            // The lines about WPF in general are in the conversation already.
            await agent.RunAsync("Fix the WPF layout", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(1, context.Stats[AgentStats.RequestSkill]);
            var note = Assert.Single(agent.Session.History, m => m.Content?.Contains("[wpf, Layout]") == true);
            Assert.DoesNotContain("[wpf]", note.Content);
        }
    }
}
