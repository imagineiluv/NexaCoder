using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;
using Xunit.Abstractions;

namespace NexaCoder.Tests
{
    /// <summary>
    /// What makes old, large programs hard to follow: copies of files that no project compiles, projects that know each other only by
    /// their DLL, classes in many parts, handlers that are called by a name put together from a tag, events that raise events.
    /// </summary>
    public class LargeCodeTests
    {
        readonly ITestOutputHelper _output;

        public LargeCodeTests(ITestOutputHelper output) => _output = output;

        static string Project(string assembly, string items) => "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n" +
            $"  <PropertyGroup><AssemblyName>{assembly}</AssemblyName><OutputType>Library</OutputType><TargetFrameworkVersion>v4.8</TargetFrameworkVersion></PropertyGroup>\n  <ItemGroup>\n    <Reference Include=\"System\" />\n{items}  </ItemGroup>\n</Project>\n";

        static string Compile(params string[] files) => string.Concat(files.Select(f => $"    <Compile Include=\"{f}\" />\n"));

        static TempRepo Bakery()
        {
            var repo = new TempRepo();
            repo.Write("src/Devices/Devices.csproj", Project("Bakery.Devices", Compile("Port.cs", "Hub.cs")));
            repo.Write("src/Devices/Port.cs", @"using System;
namespace Bakery.Devices
{
    public class Port
    {
        public event EventHandler<string> Changed;
        public void Poll(string tag)
        {
            Changed?.Invoke(this, tag);
        }
    }
}
");
            repo.Write("src/Devices/Hub.cs", @"using System;
namespace Bakery.Devices
{
    public class Hub
    {
        readonly Port _port = new Port();
        public event EventHandler<string> TagChanged;
        public void Open()
        {
            _port.Changed += (s, e) => { TagChanged?.Invoke(this, e); };
        }
    }
}
");
            repo.Write("src/Server/Server.csproj", Project("Bakery.Server",
                "    <Reference Include=\"Bakery.Devices\"><HintPath>..\\..\\bin\\Bakery.Devices.dll</HintPath></Reference>\n" + Compile("OvenServer.cs", "OvenServer.Tags.cs", "Handlers.cs", "Tags.cs")));
            repo.Write("src/Server/OvenServer.cs", @"using Bakery.Devices;
namespace Bakery
{
    public partial class OvenServer
    {
        readonly Hub _hub = new Hub();
        public void Start()
        {
            _hub.TagChanged += (s, e) => { OnTag(e); };
            _hub.Open();
        }
        void OnTag(string tag)
        {
            Dispatch(tag);
        }
    }
}
");
            repo.Write("src/Server/OvenServer.Tags.cs", @"using System.Linq;
namespace Bakery
{
    public partial class OvenServer
    {
        void Dispatch(string tag)
        {
            if (new[] { Tags.DOOR_OPEN }.Contains(tag)) Run(""NET"", Tags.DOOR_OPEN, tag);
        }
        void Run(string kind, string name, object value)
        {
            var method = typeof(Handlers).GetMethod(kind + ""_"" + name);
            method.Invoke(new Handlers(), new[] { value });
        }
    }
}
");
            repo.Write("src/Server/Tags.cs", "namespace Bakery\n{\n    static class Tags\n    {\n        public const string DOOR_OPEN = \"DOOR_OPEN\";\n    }\n}\n");
            repo.Write("src/Server/Handlers.cs", @"namespace Bakery
{
    public class HandlersBase
    {
        protected virtual void Report(object value) { Journal.Write(value); }
    }
    public class Handlers : HandlersBase
    {
        public void NET_DOOR_OPEN(object value)
        {
            Report(value);
        }
        public void BUS_DOOR_OPEN(object value) { }
        protected override void Report(object value)
        {
            base.Report(value);
        }
    }
    static class Journal { public static void Write(object value) { } }
}
");
            repo.Write("src/Server/Old/Handlers.cs", @"namespace Bakery
{
    public class Handlers
    {
        public void NET_DOOR_OPEN(object value) { Forgotten.Drop(value); }
    }
    static class Forgotten { public static void Drop(object value) { } }
}
");
            return repo;
        }

        async Task<string> NoteAsync(ToolContext context, string request)
        {
            var note = (await new CodeFlow(context, new SymbolIndex()).FollowAsync(request, _ => { }, CancellationToken.None))?.Note ?? "";
            _output.WriteLine(note);
            return note;
        }

        [Fact]
        public async Task A_tag_leads_to_its_handler_and_all_the_way_back_to_the_device()
        {
            using var repo = Bakery();
            var note = await NoteAsync(repo.Context(), "DOOR_OPEN 태그가 바뀌면 어떤 메서드를 거치는지 설명해 줘. NET 방식만.");
            Assert.StartsWith("- Handlers.NET_DOOR_OPEN (src/Server/Handlers.cs:9)", note.Substring(note.IndexOf("\n- ") + 1));
            Assert.Contains("called by OvenServer.Dispatch (src/Server/OvenServer.Tags.cs:8) by its name through OvenServer.Run", note);
            Assert.Contains("which is reached from OvenServer.OnTag (src/Server/OvenServer.cs:14) <- Hub.Open (src/Devices/Hub.cs:10, raises TagChanged, connected in OvenServer.Start (OvenServer.cs:9))" +
                " <- Port.Poll (src/Devices/Port.cs:9, raises Changed, connected in Hub.Open (Hub.cs:10))", note);
        }

        /// <summary>A handler that connects another one: the inner event is the reason, not the one that only connected it.</summary>
        [Fact]
        public async Task Back_through_a_handler_inside_of_another_one()
        {
            using var repo = new TempRepo();
            repo.Write("Door.cs", "using System;\nclass Door\n{\n    public event EventHandler Moved;\n    public void Poll()\n    {\n        Moved?.Invoke(this, EventArgs.Empty);\n    }\n}\n");
            repo.Write("House.cs", "using System;\nusing System.Collections.Generic;\nclass House\n{\n    public event EventHandler Added;\n    public void Add(Door door)\n    {\n        Added?.Invoke(door, EventArgs.Empty);\n    }\n}\n");
            repo.Write("Hub.cs", "using System;\nclass Hub\n{\n    readonly House _house = new House();\n    public event EventHandler DoorMoved;\n    public void Connect()\n    {\n        _house.Added += (s, e) =>\n        {\n            if (s is Door door)\n            {\n" +
                "                door.Moved += (ss, ee) => { DoorMoved?.Invoke(this, ee); };\n            }\n        };\n    }\n}\n");
            repo.Write("Alarm.cs", "class Alarm\n{\n    readonly Hub _hub = new Hub();\n    public void Start() { _hub.DoorMoved += (s, e) => { OnMoved(); }; }\n    void OnMoved() { Ring(); }\n    public void Ring()\n    {\n        System.Console.Beep();\n    }\n}\n");
            Assert.Contains("which is reached from Hub.Connect (Hub.cs:12, raises DoorMoved, connected in Alarm.Start (Alarm.cs:4)) <- Door.Poll (Door.cs:7, raises Moved, connected in Hub.Connect (Hub.cs:12))\n",
                await NoteAsync(repo.Context(), "Alarm.Ring이 어떻게 불리는지 설명해 줘"));
        }

        [Fact]
        public async Task Files_of_no_project_are_not_followed_and_say_so()
        {
            using var repo = Bakery();
            var context = repo.Context();
            var note = await NoteAsync(context, "Handlers.NET_DOOR_OPEN 분석해 줘");
            Assert.DoesNotContain("Forgotten", note);
            Assert.Contains("(Not followed, as no project compiles them, so they are no part of the program: src/Server/Old/ (1 file))", note);

            var symbols = (await new FindSymbolTool(new SymbolIndex()).Run(context, new { name = "NET_DOOR_OPEN" })).Output;
            _output.WriteLine(symbols);
            Assert.True(symbols.IndexOf("src/Server/Handlers.cs") < symbols.IndexOf("src/Server/Old/Handlers.cs"));
            Assert.Contains(CompiledFiles.Mark, symbols.Substring(symbols.IndexOf("src/Server/Old/Handlers.cs")));
            Assert.Contains(CompiledFiles.Mark, (await new ReadTool().Run(context, new { path = "src/Server/Old/Handlers.cs" })).Output);
            Assert.DoesNotContain(CompiledFiles.Mark, (await new ReadTool().Run(context, new { path = "src/Server/Handlers.cs" })).Output);
        }

        [Fact]
        public async Task Nothing_is_left_out_where_the_projects_do_not_tell()
        {
            using var repo = Bakery();
            repo.Write("tools/Tool.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>");
            repo.Write("tools/Deep/Tool.cs", "class Tool { }\n");
            repo.Write("web/Default.aspx.cs", "class Default { }\n");
            var files = CompiledFiles.Of(repo.Context());
            Assert.False(files.IsLeftOut(repo.Path_("tools/Deep/Tool.cs")));
            Assert.False(files.IsLeftOut(repo.Path_("web/Default.aspx.cs")));
            Assert.True(files.IsLeftOut(repo.Path_("src/Server/Old/Handlers.cs")));

            using var plain = new TempRepo();
            plain.Write("A.cs", "class A { }\n");
            Assert.False(CompiledFiles.Of(plain.Context()).IsLeftOut(plain.Path_("A.cs")));

            // A project that cannot be read may compile any of them.
            repo.Write("src/Broken.csproj", "<Project");
            Assert.False(CompiledFiles.Of(repo.Context()).IsLeftOut(repo.Path_("src/Server/Old/Handlers.cs")));
        }

        [Fact]
        public async Task A_method_called_by_a_put_together_name_does_not_look_unused()
        {
            using var repo = Bakery();
            var result = await new FindReferencesTool(new SemanticWorkspace(), new SymbolIndex()).Run(repo.Context(), new { name = "Handlers.NET_DOOR_OPEN" });
            _output.WriteLine(result.Output);
            Assert.Contains("Called by a name that is put together when the program runs (1)", result.Output);
            Assert.Contains("src/Server/OvenServer.Tags.cs:8  if (new[] { Tags.DOOR_OPEN }.Contains(tag)) Run(\"NET\", Tags.DOOR_OPEN, tag);   (by its name through OvenServer.Run)", result.Output);

            var other = await new FindReferencesTool(new SemanticWorkspace(), new SymbolIndex()).Run(repo.Context(), new { name = "Handlers.BUS_DOOR_OPEN" });
            Assert.DoesNotContain("Called by a name", other.Output);
        }

        [Fact]
        public async Task A_dll_that_a_project_of_the_repository_builds_is_that_project()
        {
            using var repo = Bakery();
            var result = await new FindReferencesTool(new SemanticWorkspace()).Run(repo.Context(), new { name = "Hub.Open" });
            _output.WriteLine(result.Output);
            Assert.Contains("src/Server/OvenServer.cs:10", result.Output);
            Assert.DoesNotContain("not found", result.Output);

            // System.Core is there although the project does not name it: MSBuild adds it.
            var server = ProjectReader.Read(repo.Path_("src/Server/Server.csproj"), repo.Root);
            Assert.Contains(server.References, r => r.EndsWith("System.Core.dll", System.StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task The_files_of_a_shared_project_belong_to_those_that_import_it()
        {
            using var repo = new TempRepo();
            repo.Write("Shared/Shared.projitems", "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup><Compile Include=\"$(MSBuildThisFileDirectory)Clock.cs\" /></ItemGroup></Project>");
            repo.Write("Shared/Clock.cs", "namespace Shared { public class Clock { public void Tick() { } } }\n");
            repo.Write("App/App.csproj", Project("App", Compile("Main.cs")).Replace("</Project>", "  <Import Project=\"..\\Shared\\Shared.projitems\" Label=\"Shared\" />\n</Project>"));
            repo.Write("App/Main.cs", "class Main { void Run() { new Shared.Clock().Tick(); } }\n");
            Assert.Contains(repo.Path_("Shared/Clock.cs"), ProjectReader.Read(repo.Path_("App/App.csproj"), repo.Root).SourceFiles);
            Assert.False(CompiledFiles.Of(repo.Context()).IsLeftOut(repo.Path_("Shared/Clock.cs")));
            Assert.Contains("App/Main.cs:1", (await new FindReferencesTool(new SemanticWorkspace()).Run(repo.Context(), new { name = "Clock.Tick" })).Output);
        }

        [Fact]
        public async Task Members_of_other_parts_and_of_the_base_class_have_their_type()
        {
            using var repo = new TempRepo();
            repo.Write("Shop.cs", "partial class Shop : Store\n{\n    Till _till;\n}\nclass Store { protected Safe Keep; public virtual void Close() { Keep.Lock(); } }\n");
            repo.Write("Shop.Day.cs", "partial class Shop\n{\n    public override void Close()\n    {\n        _till.Count();\n        Keep.Lock();\n        base.Close();\n    }\n}\n");
            repo.Write("Parts.cs", "class Till { public void Count() { } }\nclass Safe { public void Lock() { } }\nclass Other { public void Count() { } public void Lock() { } public void Close() { } }\n");
            var note = await NoteAsync(repo.Context(), "Shop.Close 설명해 줘");
            Assert.Contains("calls Till.Count (Parts.cs:1)", note);
            Assert.Contains("calls Store.Close (Shop.cs:5)", note);
            Assert.Contains("Safe.Lock (Parts.cs:2)", note);
            Assert.DoesNotContain("Other.", note.Substring(0, note.IndexOf("The code of these places")));
        }

        [Fact]
        public async Task Many_classes_that_override_a_method_are_named_on_one_line()
        {
            using var repo = new TempRepo();
            repo.Write("Machine.cs", "class Machine\n{\n    public void Start() { Prepare(); }\n    protected virtual void Prepare() { Lamp.On(); }\n}\nstatic class Lamp { public static void On() { Power.Use(); } }\nstatic class Power { public static void Use() { } }\n");
            repo.Write("Kinds.cs", string.Concat(Enumerable.Range(0, 20).Select(i => $"class Kind{i} : Machine {{ protected override void Prepare() {{ Power.Use(); }} }}\n")));
            var note = await NoteAsync(repo.Context(), "Machine.Start 설명해 줘");
            Assert.Contains("calls Machine.Prepare (Machine.cs:4)\n      calls Lamp.On (Machine.cs:6)", note);
            Assert.Contains("Machine.Prepare is overridden in 20 classes: Kind0, Kind1, Kind2, Kind3, Kind4, Kind5, ...\n", note);
            Assert.DoesNotContain("which can be Kind", note);
        }

        [Fact]
        public async Task The_branch_the_request_names_comes_first()
        {
            using var repo = new TempRepo();
            var kinds = Enumerable.Range(0, 40).Select(i => "Step" + (char)('A' + i / 26) + (char)('a' + i % 26)).Concat(new[] { "Begin", "Weigh" }).ToList();
            repo.Write("Line.cs", "class Line\n{\n    public void OnCommand(string kind)\n    {\n" + string.Concat(kinds.Select(k => $"        if (kind == \"{k}\") new {k}Work().Do{k}();\n")) + "    }\n}\n");
            repo.Write("Work.cs", string.Concat(kinds.Select(k => $"class {k}Work\n{{\n    public void Do{k}() {{ First{k}(); Last{k}(); }}\n    void First{k}() {{ Tools.Use{k}(); }}\n    void Last{k}() {{ Tools.Use{k}(); }}\n}}\n")));
            repo.Write("Tools.cs", "static class Tools\n{\n" + string.Concat(kinds.Select(k => $"    public static void Use{k}() {{ }}\n")) + "}\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 4096;
            var note = await NoteAsync(repo.Context(config: config), "Line.OnCommand에 BEGIN 명령이 오면 어떻게 되는지 설명해 줘");
            var list = note.Substring(0, note.IndexOf("The code of these places"));
            Assert.Contains("calls BeginWork.DoBegin", list);
            Assert.Contains("calls BeginWork.LastBegin", list);
            Assert.DoesNotContain("WeighWork.LastWeigh", list);
        }

        [Fact]
        public async Task The_way_to_the_one_instance_of_a_class_is_no_step()
        {
            using var repo = new TempRepo();
            repo.Write("Stock.cs", "class Stock\n{\n    static Stock _one;\n    public static Stock GetInstance() { return _one ?? (_one = new Stock()); }\n    public void Take() { }\n}\n");
            repo.Write("Shop.cs", "class Shop\n{\n    public void Sell()\n    {\n        Stock.GetInstance().Take();\n    }\n}\n");
            var note = await NoteAsync(repo.Context(), "Shop.Sell 설명해 줘");
            Assert.Contains("calls Stock.Take (Stock.cs:5)", note);
            Assert.DoesNotContain("calls Stock.GetInstance", note);
        }

        static TempRepo BakeryApp()
        {
            var repo = Bakery();
            repo.Write("src/App/App.csproj", Project("Bakery.App", Compile("Program.cs", "MainForm.cs", "MainForm.Designer.cs", "OrderForm.cs") + "    <ProjectReference Include=\"..\\Server\\Server.csproj\" />\n").Replace("Library", "WinExe"));
            repo.Write("src/App/Program.cs", "namespace Bakery.App\n{\n    static class Program\n    {\n        static void Main()\n        {\n            Application.Run(new MainForm());\n        }\n    }\n}\n");
            repo.Write("src/App/MainForm.cs", @"namespace Bakery.App
{
    public partial class MainForm : Form
    {
        readonly OvenServer _server = new OvenServer();
        public MainForm()
        {
            InitializeComponent();
        }
        private void MainForm_Load(object sender, EventArgs e)
        {
            _server.Start();
        }
        private void ordersButton_Click(object sender, EventArgs e)
        {
            new OrderForm().Show();
        }
        private void Unused() { }
    }
}
");
            repo.Write("src/App/MainForm.Designer.cs", @"namespace Bakery.App
{
    partial class MainForm
    {
        private void InitializeComponent()
        {
            this.ordersButton = new System.Windows.Forms.Button();
            this.ordersButton.Click += new System.EventHandler(this.ordersButton_Click);
            this.Load += new System.EventHandler(this.MainForm_Load);
        }
        private System.Windows.Forms.Button ordersButton;
    }
}
");
            repo.Write("src/App/OrderForm.cs", "namespace Bakery.App\n{\n    public class OrderForm : Form\n    {\n        protected override void OnLoad(EventArgs e)\n        {\n            base.OnLoad(e);\n            Fill();\n        }\n        void Fill() { }\n    }\n}\n");
            repo.Write("tools/Clean/Clean.csproj", Project("Clean", Compile("Program.cs")).Replace("Library", "Exe"));
            repo.Write("tools/Clean/Program.cs", "namespace Clean\n{\n    static class Program\n    {\n        static void Main() { Sweep(); }\n        static void Sweep() { }\n    }\n}\n");
            repo.Write("tests/Server.Tests/Server.Tests.csproj", Project("Server.Tests", Compile("ServerTests.cs")));
            repo.Write("tests/Server.Tests/ServerTests.cs", "class ServerTests { void Test() { } }\n");
            return repo;
        }

        [Theory]
        [InlineData("이 코드의 전체 구조를 분석해 줘. 프로그램이 어디서 시작하고 켜질 때 어떤 순서로 초기화되는지 설명해 줘.")]
        [InlineData("Explain the architecture of this solution and what happens when the program starts.")]
        public async Task A_question_about_the_whole_gets_the_projects_and_where_the_program_starts(string request)
        {
            using var repo = BakeryApp();
            var note = await NoteAsync(repo.Context(), request);
            Assert.StartsWith("How this repository is built up", note);
            Assert.Contains("- App (src/App/App.csproj): program, 33 lines, starts in Program.Main (src/App/Program.cs:5); largest classes: MainForm, OrderForm; uses Server\n", note);
            Assert.Contains("- Devices (src/Devices/Devices.csproj): library, ", note);
            Assert.Contains("used by Server", note);
            Assert.Contains("- 1 test project", note);
            Assert.True(note.IndexOf("- App (") < note.IndexOf("- Clean (") && note.IndexOf("- Clean (") < note.IndexOf("- Server ("));

            // From the main program on, not from the tool: through the form and the handler that only the designer names.
            Assert.Contains("- Program.Main (src/App/Program.cs:5)", note);
            Assert.DoesNotContain("Sweep", note);
            Assert.Contains("calls MainForm.MainForm_Load (MainForm.cs:10) (runs when it opens)", note);
            Assert.Contains("calls OvenServer.Start (src/Server/OvenServer.cs:7)", note);
        }

        [Fact]
        public async Task Handlers_that_only_the_designer_connects_have_a_caller()
        {
            using var repo = BakeryApp();
            var note = await NoteAsync(repo.Context(), "MainForm.ordersButton_Click 설명해 줘");
            Assert.Contains("called by the designer (src/App/MainForm.Designer.cs:8) connected to Click", note);
            Assert.Contains("calls OrderForm.OnLoad (src/App/OrderForm.cs:5) (runs when it opens)", note);

            note = await NoteAsync(repo.Context(), "OvenServer.Start 설명해 줘");
            Assert.Contains("called by MainForm.MainForm_Load (src/App/MainForm.cs:12)", note);
            Assert.Contains("which is reached from Program.Main (src/App/Program.cs:7, by opening it)", note);
        }

        [Fact]
        public async Task A_wpf_program_starts_in_its_app_xaml()
        {
            using var repo = new TempRepo();
            repo.Write("Shop.csproj", Project("Shop", Compile("App.xaml.cs", "MainWindow.xaml.cs")).Replace("Library", "WinExe"));
            repo.Write("App.xaml", "<Application x:Class=\"Shop.App\" StartupUri=\"MainWindow.xaml\" />\n");
            repo.Write("App.xaml.cs", "namespace Shop\n{\n    public partial class App : Application\n    {\n        protected override void OnStartup(StartupEventArgs e) { Settings.Load(); }\n    }\n    static class Settings { public static void Load() { } }\n}\n");
            repo.Write("MainWindow.xaml", "<Window x:Class=\"Shop.MainWindow\" Loaded=\"Window_Loaded\">\n  <Button Loaded=\"Other\" />\n</Window>\n");
            repo.Write("MainWindow.xaml.cs", "namespace Shop\n{\n    public partial class MainWindow : Window\n    {\n        void Window_Loaded(object sender, RoutedEventArgs e) { Fill(); }\n        void Fill() { }\n        void Other(object sender, RoutedEventArgs e) { }\n    }\n}\n");
            var note = await NoteAsync(repo.Context(), "프로젝트 구조와 시작점을 설명해 줘");
            Assert.Contains("- Shop (Shop.csproj): program, 11 lines, starts in App.OnStartup (App.xaml.cs:5) and MainWindow.Window_Loaded (MainWindow.xaml.cs:5)", note);
            Assert.Contains("- MainWindow.Window_Loaded (MainWindow.xaml.cs:5)", note);
        }

        [Fact]
        public void An_overview_of_many_projects_fits_and_names_the_small_ones()
        {
            using var repo = new TempRepo();
            for (int i = 0; i < 60; i++)
            {
                repo.Write($"src/Part{i}/Part{i}.csproj", Project("Part" + i, Compile("C.cs") + (i > 0 ? $"    <ProjectReference Include=\"..\\Part{i - 1}\\Part{i - 1}.csproj\" />\n" : "")));
                repo.Write($"src/Part{i}/C.cs", $"class OfPart{i}\n{{\n" + new string('\n', i) + "}\n");
            }

            var context = repo.Context();
            var all = context.Walker.EnumerateFiles(repo.Root).ToList();
            var index = new SymbolIndex();
            var sources = all.Where(f => f.EndsWith(".cs")).ToList();
            index.Refresh(sources, 1_000_000, CancellationToken.None);
            var text = new ProgramOverview(repo.Root, all, index, new CallGraph(index, sources, CancellationToken.None), context.Display, CancellationToken.None).Write(800);
            _output.WriteLine(text);
            Assert.InRange(TokenEstimator.Estimate(text), 200, 800);
            Assert.StartsWith("- Part59 (src/Part59/): library, 62 lines", text);
            Assert.Contains("- Also: ", text);
            Assert.Contains(" and ", text.Substring(text.IndexOf("- Also: ")));
        }

        [Theory]
        [InlineData(8192, "Oven의 흐름을 분석해 줘", true)]
        [InlineData(65536, "Oven의 흐름을 분석해 줘", false)]
        public async Task With_no_room_to_read_more_a_question_is_answered_from_what_went_with_it(int window, string request, bool fromNote)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { } }\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenAnswer("Oven.Heat heats.").ThenAnswer("Oven.Heat heats the oven.");
            var note = string.Concat(Enumerable.Range(0, 260).Select(i => $"{i}| oven.Heat(step{i});\n"));
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ProjectScanner.BuildContext(repo.Root, context.Walker)))
            {
                Follow = (r, notice, ct) => Task.FromResult<FollowedCode?>(new FollowedCode(note, true) { Answer = "The answer tells: (1) where it starts." }),
                CheckAnswer = (r, answer, changed, ct) => Task.FromResult(answer.Contains("the oven") ? null : new AnswerProblem("Oven.Heat was not read.", "not read")),
            };
            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal("Oven.Heat heats the oven.", result.FinalText);
            Assert.Equal(2, llm.Requests.Count);
            foreach (var sent in llm.Requests)
            {
                Assert.Equal(fromNote, sent.Tools.Count == 0);
                Assert.Equal(fromNote, sent.Messages[0].Content!.StartsWith("You are NexaCoder. You answer a question", StringComparison.Ordinal)); // the rules for tools take no room then
                Assert.Contains(sent.Messages, m => m.Content?.Contains("oven.Heat(step259)") == true);
                Assert.Equal(fromNote ? 1 : 0, sent.Messages.Count(m => m.Content?.Contains("has no room to read files") == true && m.Content.Contains("to ask about next. The answer tells: (1) where it starts.")));
            }

            Assert.Equal(fromNote, llm.Requests[1].Messages.Last().Content!.Contains("You cannot read files now"));
            Assert.Equal(fromNote ? 1 : 0, context.Stats[AgentStats.AnswerFromNote]);

            // Never for a change: that needs the tools.
            llm = new ScriptedLlm().ThenAnswer("Facts: Oven.Heat").ThenAnswer("the oven").ThenAnswer("the oven");
            agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, "")) { Follow = (r, notice, ct) => Task.FromResult<FollowedCode?>(new FollowedCode(note, true)) };
            await agent.RunAsync("Oven.Heat의 버그를 고쳐 줘", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains(llm.Requests, r => r.Tools.Count > 0);
            Assert.DoesNotContain(agent.Session.History, m => m.Content?.Contains("has no room to read files") == true);
        }

        /// <summary>It had the code and no tools, was told to open a file first, and wrote the same answer again.</summary>
        [Theory]
        [InlineData(8192, 1)]
        [InlineData(65536, 2)]
        public async Task A_model_that_cannot_open_files_is_not_told_to(int window, int requests)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { new FrontDoor().Close(); } }\n");
            repo.Write("FrontDoor.cs", "class FrontDoor { public void Close() { } }\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            var note = string.Concat(Enumerable.Range(0, 260).Select(i => $"{i}| oven.Heat(step{i});\n"));
            var llm = new ScriptedLlm().ThenAnswer("Oven.Heat closes the FrontDoor.").ThenAnswer("Oven.Heat closes the FrontDoor.");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")) { Follow = (r, notice, ct) => Task.FromResult<FollowedCode?>(new FollowedCode(note, true)) };
            Assert.Equal("Oven.Heat closes the FrontDoor.", (await agent.RunAsync("Oven의 흐름을 분석해 줘", NullAgentObserver.Instance, CancellationToken.None)).FinalText);
            Assert.Equal(requests, llm.Requests.Count);
            Assert.Equal(requests - 1, context.Stats[AgentStats.NudgeUnseen]);
        }

        /// <summary>Four questions about a large program got no answer in 25 minutes: the model read on, and each round pushed out the one before.</summary>
        [Theory]
        [InlineData(8192, "Oven의 흐름을 분석해 줘", true)]
        [InlineData(65536, "Oven의 흐름을 분석해 줘", false)]
        [InlineData(8192, "Oven의 버그를 고쳐 줘", false)]
        public async Task Reading_ends_with_an_answer_when_a_small_window_holds_no_more(int window, string request, bool ends)
        {
            using var repo = new TempRepo();
            for (int i = 0; i < 12; i++) repo.Write($"Part{i}.cs", $"class Part{i}\n{{\n" + string.Concat(Enumerable.Range(0, 150).Select(n => $"    public int Value{n}() => {n} + Other{i}.Value{n}();\n")) + "}\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            config.Llm.MaxOutputTokens = 1024;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm();
            int reads = 0;
            for (; reads < 12; reads++) llm.ThenCall("read", new { path = $"Part{reads}.cs" });
            llm.ThenAnswer("Oven begins in Part3.cs.").ThenAnswer("Oven begins in Part3.cs.").ThenAnswer("Oven begins in Part3.cs.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""));
            var notices = new Notices();

            await agent.RunAsync(request, notices, CancellationToken.None);

            bool Said(ChatRequest sent, string text) => sent.Messages.Any(m => m.Content?.Contains(text) == true);
            Assert.Equal(ends ? 1 : 0, context.Stats[AgentStats.AnswerReadEnough]);
            Assert.Equal(ends, notices.All.Any(n => n.Contains("too small to read on")));
            if (!ends)
            {
                Assert.DoesNotContain(llm.Requests, r => Said(r, "you cannot read more"));
                return;
            }

            // Two rounds after the first loss, with a word to write down what was found; then no more tools.
            int first = llm.Requests.FindIndex(r => Said(r, "these lines stay"));
            int last = llm.Requests.FindIndex(r => Said(r, "you cannot read more"));
            Assert.InRange(first, 1, last - 1);
            Assert.InRange(llm.Requests.Count(r => r.Tools.Count > 0), 4, reads - 1); // the others are summaries
            Assert.All(llm.Requests.Skip(last), r => Assert.Empty(r.Tools));
        }

        /// <summary>A slow model read for twenty minutes; then a summary took the rest of the time, and there was no answer.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(10)]
        public async Task After_ten_minutes_the_answer_comes_before_a_summary(int minutes)
        {
            using var repo = new TempRepo();
            for (int i = 0; i < 2; i++) repo.Write($"Part{i}.cs", $"class Part{i}\n{{\n" + string.Concat(Enumerable.Range(0, 230).Select(n => $"    public int Value{n}() => {n} + Other{i}.Value{n}();\n")) + "}\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            config.Llm.MaxOutputTokens = 1024;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Part0.cs" }).ThenCall("read", new { path = "Part1.cs" });
            for (int i = 0; i < 4; i++) llm.ThenAnswer("Part0 calls Other0.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")) { ReadingTime = TimeSpan.FromMinutes(minutes) };
            var result = await agent.RunAsync("Oven의 흐름을 분석해 줘", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(minutes == 0 ? 1 : 0, context.Stats[AgentStats.AnswerReadEnough]);
            Assert.Equal(minutes == 0, llm.Requests[2].Messages.Any(m => m.Content?.Contains("you cannot read more") == true));
            Assert.Equal(minutes == 0 ? 3 : 4, llm.Requests.Count); // one of the four asks for a summary
        }

        [Theory]
        [InlineData(0, 2)]
        [InlineData(10, 4)]
        public async Task After_ten_minutes_an_answer_stands_when_its_check_brings_nothing(int minutes, int requests)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { } }\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            config.Llm.MaxOutputTokens = 1024;
            var llm = new ScriptedLlm().ThenAnswer("Oven.Heat heats.");
            for (int i = 0; i < 4; i++) llm.Then(new ChatResponse { Content = "", Reasoning = "Let me see.", FinishReason = "length" });
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""))
            {
                ReadingTime = TimeSpan.FromMinutes(minutes),
                CheckAnswer = (r, answer, changed, ct) => Task.FromResult<AnswerProblem?>(new AnswerProblem("Oven.Heat was not read.", "not read")),
            };
            var result = await agent.RunAsync("Oven의 흐름을 분석해 줘", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((AgentStopReason.Completed, "Oven.Heat heats."), (result.Reason, result.FinalText));
            Assert.Equal(requests, llm.Requests.Count);
        }

        /// <summary>Of three files read at once only the last was still there when the model got to see them.</summary>
        [Theory]
        [InlineData(8192, 1)]
        [InlineData(65536, 3)]
        public async Task Files_that_do_not_fit_together_are_shown_one_after_the_other(int window, int shown)
        {
            using var repo = new TempRepo();
            for (int i = 0; i < 3; i++) repo.Write($"Part{i}.cs", $"class Part{i}\n{{\n" + string.Concat(Enumerable.Range(0, 160).Select(n => $"    public int Value{n}() => {n} + Other{i}.Value{n}();\n")) + "}\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            config.Llm.MaxOutputTokens = 1024;
            var context = repo.Context(config: config);
            ToolCall Read(int i) => new($"r{i}", "read", $"{{\"path\":\"Part{i}.cs\"}}");
            var llm = new ScriptedLlm().Then(new ChatResponse { Content = "", ToolCalls = new[] { Read(0), Read(1), Read(2) }, FinishReason = "tool_calls" })
                .ThenCall("read", new { path = "Part1.cs" }).ThenAnswer("Part0 calls Other0, Part1 calls Other1.").ThenAnswer("Part0 calls Other0, Part1 calls Other1.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""));

            var results = new Results();
            await agent.RunAsync("Oven의 흐름을 분석해 줘", results, CancellationToken.None);

            Assert.Equal(3 - shown, context.Stats[AgentStats.ResultNotShown]);
            if (shown == 3) return;
            Assert.Contains("Not shown: the results above fill the context window already", string.Concat(agent.Session.History.Select(m => m.Content)));
            Assert.Contains("Value120()", results.Last); // asked again on its own it is there, and whole
        }

        sealed class Results : NullAgentObserver
        {
            public string Last { get; private set; } = "";
            public override void OnToolResult(ToolCall call, ToolResult result) => Last = result.Output;
        }

        /// <summary>With a slow model a summary before the last answer takes minutes: what is too much is cut off instead.</summary>
        [Fact]
        public void Tool_output_is_cut_only_as_far_as_it_has_to_be()
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            config.Llm.MaxOutputTokens = 1024;
            var session = new AgentSession();
            var lines = string.Concat(Enumerable.Range(0, 200).Select(n => $"line {n} of the file\n"));
            session.History.Add(ChatMessage.User("question"));
            foreach (var id in new[] { "a", "b" }) session.History.Add(ChatMessage.Tool(id, "read", lines));

            int all = session.History.Sum(m => TokenEstimator.Estimate(m));
            var result = ContextPruner.CutToolOutput(session, config, 0, all * 3 / 4);

            Assert.InRange(result.Used, all / 2, all * 3 / 4);
            Assert.StartsWith(ContextPruner.CutMarker + "line 0 of the file\nline 1", session.History[1].Content);
            Assert.Equal(lines, session.History[2].Content);

            ContextPruner.CutToolOutput(session, config, 0, all / 2);
            Assert.True(session.History[1].Pruned);
        }

        sealed class Notices : NullAgentObserver
        {
            public List<string> All { get; } = new();

            public override void OnNotice(string message) => All.Add(message);
        }

        [Theory]
        [InlineData("nothing")]
        [InlineData("refused")]
        [InlineData("read first")]
        public async Task An_answer_that_was_sent_back_stands_when_no_better_one_comes(string then)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { } }\n");
            var context = repo.Context();
            var llm = new ScriptedLlm().ThenAnswer("Oven.Heat heats.");
            if (then == "read first") llm.ThenCall("read", new { path = "Oven.cs" });
            if (then == "refused") llm.ThenFail(new LlmException("no such model", 404));
            else for (int i = 0; i < 4; i++) llm.ThenAnswer("");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""))
            {
                CheckAnswer = (r, answer, changed, ct) => Task.FromResult<AnswerProblem?>(new AnswerProblem("Oven.Heat was not read.", "not read")),
            };
            var notices = new Notices();
            var result = await agent.RunAsync("What does Heat do?", notices, CancellationToken.None);
            Assert.Equal((AgentStopReason.Completed, "Oven.Heat heats."), (result.Reason, result.FinalText));
            Assert.Contains(notices.All, n => n.StartsWith("The model did not get to a corrected answer.", StringComparison.Ordinal));

            // The conversation ends with an answer, so it can go on.
            Assert.Equal(Roles.Assistant, agent.Session.History.Last().Role);
            Assert.DoesNotContain(agent.Session.History, m => m.Content?.Contains("No answer") == true);
        }

        /// <summary>A slow model wrote the whole answer again after the check, as long as the first and with half of it left out.</summary>
        [Theory]
        [InlineData(8192, "Heat calls Wait for 3 seconds.", "stop", "The oven heats.\n\nHeat calls Wait for 3 seconds.")]
        [InlineData(8192, "Heat calls Wait", "length", "The oven heats.\n\nHeat calls Wait")] // what was added before the end counts
        [InlineData(8192, "고칠 내용이 없습니다.", "stop", "The oven heats.")]
        [InlineData(8192, "Nothing to correct.", "stop", "The oven heats.")]
        [InlineData(65536, "The oven heats and waits.", "stop", "The oven heats and waits.")] // with room for it, the whole answer
        public async Task In_a_small_context_the_check_brings_only_what_is_wrong_or_missing(int window, string then, string reason, string kept)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { } }\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenAnswer("The oven heats.");
            for (int i = 0; i < (reason == "length" ? 4 : 1); i++) llm.Then(new ChatResponse { Content = i == 0 ? then : "", FinishReason = i == 0 ? reason : "stop" });
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""))
            {
                CheckAnswer = (r, answer, changed, ct) => Task.FromResult<AnswerProblem?>(new AnswerProblem("Give the whole answer again.", "not read") { NoteForMore = "Write only what is missing." }),
            };
            var result = await agent.RunAsync("What does Heat do?", new Notices(), CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(kept, result.FinalText);
            Assert.Contains(window < 10_000 ? "Write only what is missing." : "Give the whole answer again.", llm.Requests[1].Messages.Last(m => m.Role == Roles.User).Content);
        }

        /// <summary>The check brought "The order is as" and the end of the output; that took the place of the whole answer.</summary>
        [Theory]
        [InlineData("Oven. ", "Oven.Heat heats, then the fan runs, and at the end the door opens.")]
        [InlineData("Oven.Heat heats, then the fan runs. ", "Oven.Heat heats, then the fan runs. Oven.Heat heats, then the fan runs.")]
        public async Task An_answer_that_was_sent_back_stands_when_the_new_one_breaks_off_before_it(string then, string kept)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { } }\n");
            var context = repo.Context();
            var llm = new ScriptedLlm().ThenAnswer("Oven.Heat heats, then the fan runs, and at the end the door opens.");
            for (int i = 0; i < 4; i++) llm.Then(new ChatResponse { Content = then, FinishReason = "length" });
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""))
            {
                CheckAnswer = (r, answer, changed, ct) => Task.FromResult<AnswerProblem?>(new AnswerProblem("The fan was not read.", "not read")),
            };
            var result = await agent.RunAsync("What does Heat do?", new Notices(), CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.StartsWith(kept, result.FinalText);
            Assert.Equal(Roles.Assistant, agent.Session.History.Last().Role);
        }

        [Theory]
        [InlineData(false)] // the numbers say that the rest has no room
        [InlineData(true)] // the server says it
        public async Task An_answer_cut_off_without_room_for_the_rest_is_kept_and_not_summarized(bool serverSays)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { } }\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            config.Llm.MaxOutputTokens = 1024;
            var first = serverSays ? "Oven.Heat heats, " : string.Concat(Enumerable.Range(0, 230).Select(i => $"step{i}, "));
            var llm = new ScriptedLlm().Then(new ChatResponse { Content = first, FinishReason = "length" });
            if (serverSays) llm.ThenFail(new LlmException("This model's maximum context length is 8192 tokens. However, your messages resulted in 9000 tokens.", 400));
            var code = new System.Text.StringBuilder();
            for (int i = 0; TokenEstimator.Estimate(code.ToString()) < (serverSays ? 3600 : 5400); i++) code.Append($"{i}| oven.Heat(step{i});\n"); // no room for a file more, but for a short reply
            var note = code.ToString();
            var notices = new Notices();
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(autoApprove: true, config: config), new SystemPromptBuilder(repo.Root, config, ""))
            {
                Follow = (r, notice, ct) => Task.FromResult<FollowedCode?>(new FollowedCode(note, true)),
            };
            var result = await agent.RunAsync("Oven.Heat 분석해 줘", notices, CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(first.Trim(), result.FinalText.Trim());
            Assert.Equal(serverSays ? 2 : 1, llm.Requests.Count);
            Assert.Contains(llm.Requests[0].Messages, m => m.Content?.Contains("cut off after 1024 tokens") == true && m.Content.Contains("at most 14 lines"));
            Assert.Contains(notices.All, n => n.Contains("no room for the rest"));
            Assert.Equal(Roles.Assistant, agent.Session.History.Last().Role);
            Assert.DoesNotContain(agent.Session.History, m => m.Kind == MessageKind.Summary);
        }

        [Theory]
        [InlineData("이 솔루션 구조 설명해 줘", true, false)]
        [InlineData("프로그램이 켜질 때 하는 일을 설명해 줘", true, false)]
        [InlineData("How is the whole project organized?", true, false)]
        [InlineData("What is the entry point?", true, false)]
        [InlineData("OvenServer의 성능 문제를 분석해 줘", false, true)]
        [InlineData("동시성 문제가 될 수 있는 곳을 찾아 줘", false, true)]
        [InlineData("화면이 왜 멈추는지 설명해 줘", false, true)]
        [InlineData("Can this deadlock?", false, true)]
        [InlineData("Explain the race conditions in Hub", false, true)]
        [InlineData("블락 처리를 설명해 줘", false, false)]
        [InlineData("주문이 어떻게 저장되는지 설명해 줘", false, false)]
        [InlineData("Explain how a clock block is drawn", false, false)]
        public void Questions_about_the_whole_and_about_threads_are_told_apart(string request, bool whole, bool threads)
        {
            Assert.Equal(whole, RuleClassifier.AsksAboutWhole(request));
            Assert.Equal(threads, RuleClassifier.AsksAboutThreads(request));
        }

        const string Kitchen = @"using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
class Kitchen
{
    readonly object _gate = new object();
    readonly List<string> _orders = new List<string>();
    readonly Oven _oven = new Oven();
    string _last;
    readonly string _name = ""kitchen"";
    public void Take(string order)
    {
        lock (_gate)
        {
            _orders.Add(order);
            _oven.Heat(order);
        }
        _last = order;
        Task.Run(() => Tell(order));
        Task.Run(() => { try { Tell(_last); } catch { } });
    }
    public void Clear() { _orders.Clear(); }
    void Tell(string order) { System.Console.WriteLine(_name + order); }
    public async void Refresh() { await Task.Delay(1); }
    public string Load() { return LoadAsync().Result; }
    Task<string> LoadAsync() { return Task.FromResult(string.Join("","", _orders)); }
    void Spin() { while (true) { Tell(""""); } }
    void Work() { while (true) { Thread.Sleep(10); } }
}
class Oven
{
    public void Heat(string order) { Wait(); }
    void Wait() { Thread.Sleep(3000); }
}
class Quiet
{
    int _count;
    public void Add() { _count++; }
}
";

        [Fact]
        public async Task A_question_about_threads_gets_the_locks_and_what_happens_in_them()
        {
            using var repo = new TempRepo();
            repo.Write("Kitchen.cs", Kitchen);
            var note = await NoteAsync(repo.Context(), "Kitchen의 동시성이나 성능 문제를 찾아서 설명해 줘");
            Assert.Contains("- Kitchen.Take (Kitchen.cs:13): lock (_gate) around 3 lines; while it is held it calls Oven.Heat; these calls can lead to Thread.Sleep(3000) in Oven.Wait (Kitchen.cs:33)", note);
            Assert.Contains("Kitchen.Take (Kitchen.cs:19): Task.Run that nobody waits for: the order of several is open, an exception in it is not seen", note);
            Assert.Contains("Kitchen.Take (Kitchen.cs:20): Task.Run that nobody waits for: the order of several is open\n", note);
            Assert.Contains("Kitchen.Load (Kitchen.cs:25): LoadAsync().Result blocks until the task is done", note);
            Assert.Contains("Kitchen.Refresh (Kitchen.cs:24): async void without try: an exception in it ends the program", note);
            Assert.Contains("Kitchen.Spin (Kitchen.cs:27): endless loop without waiting", note);
            Assert.DoesNotContain("Kitchen.Work (Kitchen.cs:28): endless", note);
            Assert.Contains("field Kitchen._last: set without a lock in Take (Kitchen.cs:18), read by another thread in Take (Kitchen.cs:20)", note);
            Assert.Contains("field Kitchen._orders: set without a lock in Clear (Kitchen.cs:22), set under a lock in Take (Kitchen.cs:15)", note);
            Assert.DoesNotContain("Kitchen._name", note);

            Assert.DoesNotContain("Locks, threads and waiting", await NoteAsync(repo.Context(), "Kitchen.Take가 하는 일을 설명해 줘"));
            Assert.DoesNotContain("Locks, threads and waiting", await NoteAsync(repo.Context(), "Quiet의 성능 문제를 설명해 줘"));
        }

        const string NoMemory = "HTTP 400: oMLX prefill memory guard rejected this prompt: Prefill would require ~11.41 GB peak but the prefill limit is 11.40 GB. " +
            "Raise custom_ceiling_bytes in admin Memory settings, or reduce context length.";

        [Theory]
        [InlineData(NoMemory, 400, true)]
        [InlineData("CUDA out of memory. Tried to allocate 2.00 GiB", 500, true)]
        [InlineData("[METAL] Command buffer execution failed: Insufficient Memory (00000008:kIOGPUCommandBufferCallbackErrorOutOfMemory)", 500, true)]
        [InlineData("Not enough GPU memory", 503, true)]
        [InlineData("This model's maximum context length is 8192 tokens", 400, false)]
        [InlineData("Unknown field: memory", 400, false)]
        public void A_server_without_memory_is_no_prompt_that_is_too_long(string message, int status, bool memory)
        {
            var error = new LlmException(message, status);
            Assert.Equal(memory, error.IsOutOfMemory);
            if (memory) Assert.False(error.IsContextOverflow);
            if (memory) Assert.True(error.IsTransient);
        }

        [Theory]
        [InlineData(2)] // it has room again
        [InlineData(9)] // it has not
        public async Task A_server_without_memory_is_asked_again_and_the_code_of_the_question_stays(int refusals)
        {
            using var repo = new TempRepo();
            repo.Write("Oven.cs", "class Oven { public void Heat() { } }\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 32768;
            var llm = new ScriptedLlm();
            for (int i = 0; i < Math.Min(refusals, 4); i++) llm.ThenFail(new LlmException(NoMemory, 400));
            if (refusals < 4) llm.ThenAnswer("Oven.Heat heats.");
            var notices = new Notices();
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(autoApprove: true, config: config), new SystemPromptBuilder(repo.Root, config, ""))
            {
                Follow = (r, notice, ct) => Task.FromResult<FollowedCode?>(new FollowedCode("Oven.Heat, the code of it", true)),
                MemoryWaits = new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero },
            };
            var result = await agent.RunAsync("Oven.Heat 분석해 줘", notices, CancellationToken.None);
            Assert.Equal(Math.Min(refusals, 3), notices.All.Count(n => n.Contains("no memory free for this prompt")));
            Assert.All(llm.Requests, r => Assert.Contains(r.Messages, m => m.Content?.Contains("the code of it") == true));
            Assert.Contains(agent.Session.History, m => m.Content?.Contains("Oven.Heat 분석해 줘") == true);
            Assert.Equal(refusals < 4 ? AgentStopReason.Completed : AgentStopReason.Error, result.Reason);
            if (refusals >= 4) Assert.Contains("nothing was removed from the conversation", result.FinalText);
        }

        [Theory]
        [InlineData("Prompt is too long: 8800 tokens > 8192 maximum context length", 8800, 8192)]
        [InlineData("This model's maximum context length is 8192 tokens. However, you requested 9216 tokens (8,300 in the messages, 916 in the completion).", 8300, 8192)]
        [InlineData("This model's maximum context length is 32768 tokens. However, your request has 40000 input tokens. Please reduce the length.", 40000, 32768)]
        [InlineData("The input (40000 tokens) is longer than the model's context length (32768 tokens).", 40000, 32768)]
        [InlineData("request (8800 tokens) exceeds the available context size (8192 tokens), try increasing it", 8800, 8192)]
        [InlineData("context size exceeded", null, null)]
        public void The_server_says_how_long_the_prompt_was(string message, int? sent, int? window)
        {
            var error = new LlmException("HTTP 400: " + message, 400);
            Assert.True(error.IsContextOverflow);
            Assert.Equal(sent, error.PromptTokens);
            Assert.Equal(window, error.ContextWindow);
        }

        /// <summary>Counts as a real server does for ids and numbers: far more tokens than the estimate.</summary>
        sealed class StrictLlm : ILlmClient
        {
            readonly ScriptedLlm _script;

            public StrictLlm(ScriptedLlm script) => _script = script;

            public int Refused { get; private set; }

            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                int tokens = request.Messages.Sum(m => m.Content?.Length ?? 0) / 2;
                if (tokens <= 8192) return _script.CompleteAsync(request, observer, cancellationToken);
                Refused++;
                throw new LlmException($"HTTP 400: Prompt is too long: {tokens} tokens > 8192 maximum context length", 400);
            }
        }

        [Fact]
        public async Task A_result_that_does_not_fit_is_cut_instead_of_ending_the_request()
        {
            using var repo = new TempRepo();
            for (int f = 0; f < 3; f++) repo.Write($"Ids{f}.txt", string.Concat(Enumerable.Range(0, 220).Select(i => $"entry {i} = {{abcdefab-cdef-abcd-efab-cdefabcdefab}} of the list\n")));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            config.Llm.MaxOutputTokens = 1024;
            config.Agent.Compaction = "drop"; // no answers of the script for summaries
            var context = repo.Context(config: config);
            var llm = new StrictLlm(new ScriptedLlm().ThenCall("read", new { path = "Ids0.txt" }).ThenCall("read", new { path = "Ids1.txt" }).ThenCall("read", new { path = "Ids2.txt" }).ThenAnswer("done"));
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()), context, new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("Read the three files.", NullAgentObserver.Instance, CancellationToken.None);

            _output.WriteLine(llm.Refused + " times refused, scale " + agent.Session.EstimateScale);
            Assert.Equal("done", result.FinalText);
            Assert.InRange(llm.Refused, 1, 3);
            Assert.Contains(agent.Session.History, m => m.Role == Roles.Tool && m.Content!.StartsWith(ContextPruner.CutMarker) && m.Content.Contains("entry 0 ="));
        }
    }
}
