using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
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
        public async Task The_way_to_the_one_instance_of_a_class_is_no_step()
        {
            using var repo = new TempRepo();
            repo.Write("Stock.cs", "class Stock\n{\n    static Stock _one;\n    public static Stock GetInstance() { return _one ?? (_one = new Stock()); }\n    public void Take() { }\n}\n");
            repo.Write("Shop.cs", "class Shop\n{\n    public void Sell()\n    {\n        Stock.GetInstance().Take();\n    }\n}\n");
            var note = await NoteAsync(repo.Context(), "Shop.Sell 설명해 줘");
            Assert.Contains("calls Stock.Take (Stock.cs:5)", note);
            Assert.DoesNotContain("calls Stock.GetInstance", note);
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
            var context = repo.Context(config: config);
            var read = new ChatResponse { ToolCalls = Enumerable.Range(0, 3).Select(f => new ToolCall("c" + f, "read", $"{{\"path\":\"Ids{f}.txt\"}}")).ToArray() };
            var llm = new StrictLlm(new ScriptedLlm().Then(read).ThenAnswer("done"));
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()), context, new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("Read the three files.", NullAgentObserver.Instance, CancellationToken.None);

            _output.WriteLine(llm.Refused + " times refused, scale " + agent.Session.EstimateScale);
            Assert.Equal("done", result.FinalText);
            Assert.InRange(llm.Refused, 1, 3);
            Assert.Contains(agent.Session.History, m => m.Role == Roles.Tool && m.Content!.StartsWith(ContextPruner.CutMarker) && m.Content.Contains("entry 0 ="));
        }
    }
}
