using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;
using Xunit.Abstractions;

namespace NexaCoder.Tests
{
    /// <summary>A request to explain code goes with how the code is connected, and an answer from names only goes back.</summary>
    public class CodeFlowTests
    {
        readonly ITestOutputHelper _output;

        public CodeFlowTests(ITestOutputHelper output) => _output = output;

        static TempRepo Shop()
        {
            var repo = new TempRepo();
            repo.Write("src/OrderService.cs", @"namespace Shop
{
    public class OrderService
    {
        readonly IStock _stock;
        readonly Bus _bus;
        public OrderService(IStock stock, Bus bus) { _stock = stock; _bus = bus; }

        public void Place(string id)
        {
            Check(id);
            _stock.Reserve(id);
            _bus.Publish(new OrderPlaced(id));
        }

        void Check(string id)
        {
            if (id.Length > Settings.Number(""order.maxLength"")) throw new System.ArgumentException(id);
        }
    }
}
");
            repo.Write("src/Stock.cs", @"namespace Shop
{
    public interface IStock { void Reserve(string id); }
    public class MemoryStock : IStock
    {
        public void Reserve(string id) { Log.Write(id); }
    }
    public static class Log { public static void Write(string text) { } }
}
");
            repo.Write("src/Bus.cs", @"namespace Shop
{
    public record OrderPlaced(string Id);
    public class Bus
    {
        public void Subscribe<T>(System.Action<T> take) { }
        public void Publish<T>(T sent) { }
    }
    public static class Settings
    {
        public static int Number(string key) => 1;
    }
}
");
            repo.Write("src/Mailer.cs", @"namespace Shop
{
    public class Mailer
    {
        public void Thank(OrderPlaced placed) { Send(placed.Id); }
        void Send(string to) { Log.Write(to); }
    }
}
");
            repo.Write("src/Host.cs", @"namespace Shop
{
    public class Host
    {
        public void Start(Bus bus)
        {
            var mailer = new Mailer();
            bus.Subscribe<OrderPlaced>(mailer.Thank);
        }

        public void Take(OrderService orders, string id) => orders.Place(id);
    }
}
");
            repo.Write("src/appsettings.json", "{\n  \"order\": {\n    \"maxLength\": 40\n  }\n}\n");
            repo.Write("tests/OrderTests.cs", "class OrderTests { void T(Shop.OrderService orders) { orders.Place(\"a\"); } }\n");
            return repo;
        }

        static async Task<string> NoteAsync(ToolContext context, string request) =>
            (await new CodeFlow(context, new SymbolIndex()).FollowAsync(request, _ => { }, CancellationToken.None))?.Note ?? "";

        [Fact]
        public async Task The_note_follows_calls_interfaces_events_callers_and_settings()
        {
            using var repo = Shop();
            var note = await NoteAsync(repo.Context(), "OrderService.Place가 어떻게 동작하는지 설명해 줘");
            _output.WriteLine(note);

            Assert.StartsWith(CodeFlow.Header, note);
            Assert.Contains("- OrderService.Place (src/OrderService.cs:9)", note);
            Assert.Contains("called by Host.Take (src/Host.cs:11)", note);
            Assert.DoesNotContain("OrderTests", note);
            Assert.Contains("which can be MemoryStock.Reserve (Stock.cs:6)", note);
            Assert.Contains("sends OrderPlaced -> Mailer.Thank (src/Mailer.cs:5), connected in Host.Start (Host.cs:8)", note);
            Assert.Contains("the setting \"order.maxLength\" is also in src/appsettings.json:3", note);

            // The code itself, not only the names.
            Assert.Contains("    9|         public void Place(string id)", note);
            Assert.Contains("Send(placed.Id);", note);
        }

        [Theory]
        [InlineData("typeof(Handlers).GetMethod(\"OnStart\").Invoke(new Handlers(), null);", "GetMethod")]
        [InlineData("var type = target.GetType(); var method = type.GetMethod(nameof(Handlers.OnStart)); method.Invoke(target, null);", "GetMethod")]
        [InlineData("target.GetType().InvokeMember(\"OnStart\", 0, null, target, null);", "InvokeMember")]
        [InlineData("Type.GetType(\"App.Handlers, App\").GetMethod(\"On\" + name).Invoke(target, null);", "GetMethod")]
        [InlineData("target.GetType().GetMethod($\"On{name}\").Invoke(target, null);", "GetMethod")]
        [InlineData("CallMethod(target, \"OnStart\");", "CallMethod")]
        [InlineData("var run = (Action)Delegate.CreateDelegate(typeof(Action), target, \"OnStart\"); run();", "CreateDelegate")]
        public async Task A_method_called_by_reflection_is_followed(string code, string with)
        {
            using var repo = new TempRepo();
            repo.Write("Handlers.cs", "namespace App\n{\n    class Handlers\n    {\n        public void OnStart() { Machine.Open(); }\n    }\n    static class Machine { public static void Open() { } }\n}\n");
            repo.Write("Runner.cs", "using System;\nnamespace App\n{\n    class Runner\n    {\n        public void Run(Handlers target, string name)\n        {\n            " + code + "\n        }\n        void CallMethod(object on, string name) { }\n    }\n}\n");

            var down = await NoteAsync(repo.Context(), "Runner.Run이 하는 일을 분석해 줘");
            _output.WriteLine(down);
            Assert.Contains($"calls Handlers.OnStart (Handlers.cs:5) (found by its name with {with})", down);
            Assert.Contains("Machine.Open();", down);

            var up = await NoteAsync(repo.Context(), "Handlers.OnStart는 어디서 어떻게 호출되나요?");
            Assert.Contains($"called by Runner.Run (Runner.cs:8) found by its name with {with}", up);
        }

        [Fact]
        public async Task Methods_found_by_their_attribute_or_from_xaml_are_followed()
        {
            using var repo = new TempRepo();
            repo.Write("CommandAttribute.cs", "class CommandAttribute : System.Attribute { public CommandAttribute(string name) { } }\n");
            repo.Write("Jobs.cs", "class Jobs\n{\n    [Command(\"LOAD\")]\n    public void Load() { }\n    [Command(\"UNLOAD\")]\n    public void Unload() { }\n    public void Other() { }\n}\n");
            repo.Write("Router.cs", "class Router\n{\n    public void Route(object jobs)\n    {\n        foreach (var m in jobs.GetType().GetMethods())\n            if (m.GetCustomAttribute<CommandAttribute>() != null) m.Invoke(jobs, null);\n    }\n}\n");
            repo.Write("Main.xaml", "<Window>\n  <Button Click=\"Save_Click\"/>\n</Window>\n");
            repo.Write("Main.xaml.cs", "class Main\n{\n    void Save_Click(object sender, object e) { }\n}\n");

            var note = await NoteAsync(repo.Context(), "Router.Route 흐름을 설명해 줘");
            Assert.Contains("calls Jobs.Load (Jobs.cs:3) (found by its attribute [Command])", note);
            Assert.Contains("calls Jobs.Unload (Jobs.cs:5) (found by its attribute [Command])", note);
            Assert.DoesNotContain("Jobs.Other", note);

            Assert.Contains("called by Click in Main.xaml:2", await NoteAsync(repo.Context(), "Main.Save_Click은 언제 호출되나요?"));
        }

        [Fact]
        public async Task A_name_that_only_looks_the_same_is_no_call()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A\n{\n    readonly System.IO.Stream _file;\n    public void Run()\n    {\n        _file.Close();\n        Close();\n        void Close() { }\n        System.Console.WriteLine(\"Open\");\n    }\n}\n");
            repo.Write("B.cs", "class B { public void Close() { } public void Open() { } }\n");

            var note = await NoteAsync(repo.Context(), "A.Run을 분석해 줘");
            Assert.Contains("- A.Run (A.cs:4)", note);
            Assert.DoesNotContain("B.", note);
        }

        [Fact]
        public async Task References_of_a_method_also_show_where_it_is_named_in_a_text()
        {
            using var repo = new TempRepo();
            repo.Write("Handlers.cs", "class Handlers { public void OnStart() { } }\n");
            repo.Write("Runner.cs", "class Runner\n{\n    void Run(object o)\n    {\n        o.GetType().GetMethod(\"OnStart\").Invoke(o, null); // not \"OnStart\" here\n    }\n}\n");

            var result = await new FindReferencesTool(new SemanticWorkspace()).Run(repo.Context(), new { name = "Handlers.OnStart" });
            Assert.False(result.IsError);
            Assert.Contains("No references found", result.Output);
            Assert.Contains("Named in a text (1)", result.Output);
            Assert.Contains("Runner.cs:5  o.GetType().GetMethod(\"OnStart\")", result.Output);
        }

        /// <summary>A repository with one class to start from, and what it works with.</summary>
        static TempRepo Repo(params (string File, string Text)[] files)
        {
            var repo = new TempRepo();
            foreach (var (file, text) in files) repo.Write(file, text);
            return repo;
        }

        [Fact]
        public async Task A_strategy_is_found_through_what_a_method_gives_back_and_what_a_list_holds()
        {
            const string Gateways = "interface IGateway\n{\n    bool Fits(int kind);\n    void Charge();\n}\nclass Card : IGateway\n{\n    public bool Fits(int kind) => true;\n    public void Charge() { }\n}\nclass Cash : IGateway\n{\n    public bool Fits(int kind) => false;\n    public void Charge() { }\n}\n";
            foreach (var code in new[]
            {
                "var g = _selector.For(1); g.Charge();",
                "_selector.For(1).Charge();",
                "foreach (var g in _all) g.Charge();",
                "_all.First(g => g.Fits(1)).Charge();",
                "_byKind[1].Charge();",
                "if (_byKind.TryGetValue(1, out var g)) g.Charge();",
                "_all.Where(x => x != null).ToList().ForEach(g => g.Charge());",
            })
            {
                using var repo = Repo(("Gateways.cs", Gateways),
                    ("Selector.cs", "class Selector { public IGateway For(int kind) => null; }\n"),
                    ("Payment.cs", "using System.Collections.Generic;\nclass Payment\n{\n    readonly Selector _selector;\n    readonly List<IGateway> _all;\n    readonly Dictionary<int, IGateway> _byKind;\n    public void Pay()\n    {\n        " + code + "\n    }\n}\n"));
                var note = await NoteAsync(repo.Context(), "Payment.Pay를 설명해 줘");
                Assert.True(note.Contains("which can be Card.Charge (Gateways.cs:9)") && note.Contains("which can be Cash.Charge (Gateways.cs:14)"), code + "\n" + note);
            }
        }

        [Fact]
        public async Task The_class_that_is_registered_for_an_interface_is_said()
        {
            foreach (var code in new[] { "services.AddSingleton<IStock, SqlStock>();", "container.Register(typeof(IStock), typeof(SqlStock));" })
            {
                using var repo = Repo(("Stock.cs", "interface IStock { void Take(); }\nclass SqlStock : IStock { public void Take() { } }\nclass FakeStock : IStock { public void Take() { } }\n"),
                    ("Shop.cs", "class Shop\n{\n    readonly IStock _stock;\n    public void Sell() { _stock.Take(); }\n}\n"),
                    ("Startup.cs", "class Startup\n{\n    void Configure(dynamic services, dynamic container)\n    {\n        " + code + "\n    }\n}\n"));
                var note = await NoteAsync(repo.Context(), "Shop.Sell 분석해 줘");
                Assert.Contains("which is, as registered at Startup.cs:5, SqlStock.Take (Stock.cs:2)", note);
                Assert.Contains("which can be FakeStock.Take (Stock.cs:3)", note);
            }
        }

        [Fact]
        public async Task Threads_timers_and_events_of_a_class_are_followed()
        {
            using var repo = Repo(("Machine.cs", @"using System;
using System.Threading;
enum State { Idle, Running }
class Machine
{
    public event EventHandler Changed;
    public Action<string> Done { get; set; }
    State _state;
    public void Start()
    {
        new Thread(Loop).Start();
        var timer = new Timer(Tick, null, 0, 100);
        System.Threading.Tasks.Task.Run(() => Watch());
    }
    void Loop() { _state = State.Running; Changed?.Invoke(this, EventArgs.Empty); }
    void Tick(object o) { Done(""tick""); }
    void Watch() { }
}
"), ("Panel.cs", @"using System;
class Panel
{
    readonly Machine _machine;
    public Panel() { _machine.Changed += OnChanged; _machine.Done = Show; }
    void OnChanged(object sender, EventArgs e) { }
    void Show(string text) { }
}
"), ("Other.cs", "using System;\nclass Door { public event EventHandler Changed; void Open() { Changed(this, null); } }\nclass Hall\n{\n    Door _door;\n    Hall() { _door.Changed += OnDoor; }\n    void OnDoor(object s, EventArgs e) { }\n}\n"));

            var note = await NoteAsync(repo.Context(), "Machine.Start가 어떻게 동작하는지 설명해 줘");
            _output.WriteLine(note);
            Assert.Contains("hands on Machine.Loop (Machine.cs:15) [sets _state = State.Running] (handed to Thread)", note);
            Assert.Contains("sends Changed -> Panel.OnChanged (Panel.cs:6), connected in new Panel (Panel.cs:5)", note);
            Assert.Contains("hands on Machine.Tick (Machine.cs:16) (handed to Timer)", note);
            Assert.Contains("sends Done -> Panel.Show (Panel.cs:7)", note);
            Assert.Contains("Machine.Watch (Machine.cs:17)", note);
            Assert.DoesNotContain("Hall.OnDoor", note); // the event of another class
        }

        static string LongMethod()
        {
            var body = string.Concat(Enumerable.Range(0, 60).Select(i => $"        x += {i};\n        y -= {i};\n"));
            return "class Big\n{\n    public int Run(int x)\n    {\n        int y = 0;\n" + body + "        if (x > 10)\n        {\n            Save(x);\n        }\n" + body + "        return y;\n    }\n    void Save(int x) { System.Console.Write(x); }\n}\n";
        }

        [Fact]
        public async Task A_long_method_is_shown_by_its_branches_and_read_in_parts()
        {
            using var repo = Repo(("Big.cs", LongMethod()));
            var asked = new System.Collections.Generic.List<string>();
            var notices = new System.Collections.Generic.List<string>();
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            var context = repo.Context(config: config);
            var flow = new CodeFlow(context, new SymbolIndex())
            {
                Ask = (rules, question, ct) =>
                {
                    asked.Add(question);
                    return Task.FromResult<string?>("Big.Run (Big.cs:3): note " + asked.Count);
                },
            };

            var note = (await flow.FollowAsync("Big.Run 분석해 줘", notices.Add, CancellationToken.None))!;
            Assert.Contains("only its branches and calls", note.Note);
            Assert.Contains("  126|         if (x > 10)", note.Note);
            Assert.Contains("  128|             Save(x);", note.Note);
            Assert.DoesNotContain("x += 7;", note.Note);

            Assert.InRange(asked.Count, 1, 4);
            Assert.Contains("Part 1 of " + asked.Count, asked[0]);
            Assert.Contains("x += 7;", asked[0]);
            Assert.Contains("Big.Run (Big.cs:3): note 1", note.Note);
            Assert.Contains(notices, n => n.Contains("does not fit into the context at once"));
            Assert.Equal(asked.Count, context.Stats[AgentStats.RequestFlowParts]);

            // The same question again: its code is in the conversation.
            Assert.Null(await flow.FollowAsync("Big.Run 분석해 줘", notices.Add, CancellationToken.None));

            config.Agent.CodeFlowParts = 0;
            asked.Clear();
            await new CodeFlow(context, new SymbolIndex()) { Ask = flow.Ask }.FollowAsync("Big.Run 분석해 줘", notices.Add, CancellationToken.None);
            Assert.Empty(asked);
        }

        [Theory]
        [InlineData(8192, "At most 5 lines, in all no more than 122 words.")]
        [InlineData(40000, "At most 12 lines.")]
        public async Task The_notes_of_a_part_are_as_long_as_what_is_kept_of_them(int window, string length)
        {
            using var repo = Repo(("Big.cs", LongMethod()), ("Bigger.cs", string.Concat(Enumerable.Repeat(LongMethod(), 12).Select((c, i) => c.Replace("class Big", "class Bigger" + i)))));
            var asked = new System.Collections.Generic.List<string>();
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            var flow = new CodeFlow(repo.Context(config: config), new SymbolIndex()) { Ask = (_, question, _) => { asked.Add(question); return Task.FromResult<string?>("note"); } };
            await flow.FollowAsync("Bigger1.Run, Bigger2.Run, Bigger3.Run, Bigger4.Run, Bigger5.Run, Bigger6.Run, Bigger7.Run 분석해 줘", _ => { }, CancellationToken.None);
            Assert.NotEmpty(asked);
            Assert.All(asked, q => Assert.Contains(length, q));
        }

        [Fact]
        public async Task With_room_in_a_small_window_more_code_goes_with_a_question()
        {
            using var repo = Repo(("Line.cs", "class Line\n{\n" + string.Concat(Enumerable.Range(0, 12).Select(m => $"    public void Step{m}()\n    {{\n" + string.Concat(Enumerable.Range(0, 14).Select(n => $"        Log.Write(\"step {m} has reached part {n}\");\n")) + $"        {(m == 0 ? string.Concat(Enumerable.Range(1, 11).Select(s => $"Step{s}(); ")) : "")}\n    }}\n\n")) + "}\n"));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            int Shown(string note) => System.Text.RegularExpressions.Regex.Matches(note, @"public void Step\d+\(\)").Count;
            async Task<string> Note(int room) => (await new CodeFlow(repo.Context(config: config), new SymbolIndex()) { RoomForAnswer = () => room }.FollowAsync("Line.Step0 분석해 줘", _ => { }, CancellationToken.None))!.Note;
            int usual = Shown(await Note(0)), more = Shown(await Note(6800));
            Assert.InRange(usual, 1, 11);
            Assert.True(more > usual, $"{usual} methods, {more} with room");
            Assert.InRange(TokenEstimator.Estimate(await Note(100_000)), 0, 2 * CodeFlow.Budget(8192) + 600); // no more than twice as much
        }

        [Fact]
        public async Task A_slow_model_does_not_read_all_parts_first()
        {
            using var repo = Repo(("Big.cs", LongMethod()), ("Bigger.cs", LongMethod().Replace("class Big", "class Bigger")), ("Biggest.cs", LongMethod().Replace("class Big", "class Biggest")));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            foreach (var slow in new[] { false, true })
            {
                int asked = 0;
                var notices = new System.Collections.Generic.List<string>();
                var flow = new CodeFlow(repo.Context(config: config), new SymbolIndex())
                {
                    Ask = (rules, question, ct) => Task.FromResult<string?>("note " + ++asked),
                    PartsTimeLimit = slow ? TimeSpan.Zero : TimeSpan.FromMinutes(5),
                    NoticeAfter = TimeSpan.FromTicks(-1),
                };
                var note = (await flow.FollowAsync("Big.Run, Bigger.Run, Biggest.Run 분석해 줘", notices.Add, CancellationToken.None))!.Note;
                Assert.Contains("note 1", note);
                Assert.Equal(slow, !note.Contains("note 2"));
                Assert.Equal(slow, notices.Any(n => n.StartsWith("Read part 1 of ", StringComparison.Ordinal) && n.EndsWith("so the answer comes without the others.", StringComparison.Ordinal)));
            }
        }

        [Fact]
        public async Task One_part_does_not_take_longer_than_all_may()
        {
            using var repo = Repo(("Big.cs", LongMethod()), ("Bigger.cs", LongMethod().Replace("class Big", "class Bigger")), ("Biggest.cs", LongMethod().Replace("class Big", "class Biggest")));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            int asked = 0;
            var notices = new System.Collections.Generic.List<string>();
            var flow = new CodeFlow(repo.Context(config: config), new SymbolIndex())
            {
                Ask = async (rules, question, ct) =>
                {
                    if (++asked == 2) await Task.Delay(TimeSpan.FromMinutes(5), ct);
                    return "note " + asked;
                },
                PartsTimeLimit = TimeSpan.FromSeconds(1),
            };
            var note = (await flow.FollowAsync("Big.Run, Bigger.Run, Biggest.Run 분석해 줘", notices.Add, CancellationToken.None))!.Note;
            Assert.Contains("note 1", note);
            Assert.DoesNotContain("note 2", note);
            Assert.Equal(2, asked);
            Assert.Contains(notices, n => n.StartsWith("Part 2 of ", StringComparison.Ordinal) && n.EndsWith("the answer comes without it and the others.", StringComparison.Ordinal));

            // Stopped by the user, not by the time.
            using var stop = new CancellationTokenSource();
            flow.Ask = (rules, question, ct) =>
            {
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult<string?>("");
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CodeFlow(repo.Context(config: config), new SymbolIndex()) { Ask = flow.Ask }.FollowAsync("Big.Run, Bigger.Run, Biggest.Run 분석해 줘", notices.Add, stop.Token));
        }

        [Fact]
        public async Task A_request_in_words_only_starts_at_the_classes_the_model_picks()
        {
            using var repo = Shop();
            string? list = null;
            var flow = new CodeFlow(repo.Context(), new SymbolIndex())
            {
                Ask = (rules, question, ct) =>
                {
                    list ??= question;
                    return Task.FromResult<string?>("- OrderService\n- NoSuchThing\nnone");
                },
            };
            var note = (await flow.FollowAsync("주문 처리 흐름을 분석해 줘", _ => { }, CancellationToken.None))!;
            Assert.Contains("OrderService: Place", list);
            Assert.Contains("- OrderService.Place (src/OrderService.cs:9)", note.Note);
            Assert.True(note.HasCode);

            flow = new CodeFlow(repo.Context(), new SymbolIndex()) { Ask = (_, _, _) => Task.FromResult<string?>("none") };
            var steps = (await flow.FollowAsync("이 프로젝트 전체를 설명해 줘", _ => { }, CancellationToken.None))!;
            Assert.False(steps.HasCode);
            Assert.StartsWith("Steps that work well for explaining code", steps.Note);
        }

        [Fact]
        public async Task Many_methods_of_one_event_are_named_on_one_line()
        {
            var names = Enumerable.Range(0, 20).Select(i => "OnBit" + i).ToList();
            using var repo = Repo(("Signal.cs", "using System;\nclass Signal { public event Action Changed; }\n"),
                ("Screen.cs", "class Screen\n{\n    readonly Signal[] _bits;\n    public void Open()\n    {\n" + string.Concat(names.Select((n, i) => $"        _bits[{i}].Changed += {n};\n")) + "        Refresh();\n    }\n    void Refresh() { }\n" + string.Concat(names.Select(n => $"    void {n}() {{ Refresh(); }}\n")) + "}\n"));
            var note = await NoteAsync(repo.Context(), "Screen.Open 분석해 줘");
            Assert.Contains("20 methods connected to Changed: Screen.OnBit0 (Screen.cs:29), Screen.OnBit1 (Screen.cs:30)", note);
            Assert.Contains("Screen.OnBit11 (Screen.cs:40) and 8 more\n", note);
            Assert.Contains("also uses Screen.Refresh (Screen.cs:28), as much other code does", note);
        }

        [Fact]
        public async Task Values_of_settings_are_shown_but_never_those_of_passwords()
        {
            using var repo = Repo(("Mail.cs", "class Mail\n{\n    public void Open(dynamic config)\n    {\n        Connect(config[\"Mail:Host\"], config[\"Mail:Password\"]);\n    }\n    void Connect(string host, string password) { }\n}\n"),
                ("appsettings.json", "{\n  \"Mail\": {\n    \"Host\": \"mail.local\",\n    \"Password\": \"hunter22\"\n  }\n}\n"));
            var note = await NoteAsync(repo.Context(), "Mail.Open 분석해 줘");
            Assert.Contains("the setting \"Mail:Host\" is also in appsettings.json:3 `\"Host\": \"mail.local\",`", note);
            Assert.Contains("the setting \"Mail:Password\" is also in appsettings.json:4 `(its value is not shown here)`", note);
            Assert.DoesNotContain("hunter22", note);
        }

        [Fact]
        public async Task The_user_is_told_when_following_the_code_takes_long()
        {
            using var repo = Shop();
            var notices = new System.Collections.Generic.List<string>();
            var flow = new CodeFlow(repo.Context(), new SymbolIndex()) { NoticeAfter = TimeSpan.Zero };
            Assert.True((await flow.FollowAsync("OrderService.Place 설명해 줘", notices.Add, CancellationToken.None))!.HasCode);
            Assert.Contains(notices, n => n.StartsWith("Reading the C# files", StringComparison.Ordinal));

            notices.Clear();
            flow = new CodeFlow(repo.Context(), new SymbolIndex()) { TimeLimit = TimeSpan.Zero };
            Assert.Null(await flow.FollowAsync("OrderService.Place 설명해 줘", notices.Add, CancellationToken.None));
            Assert.Contains(notices, n => n.StartsWith("Following the code took longer", StringComparison.Ordinal));
        }

        [Fact]
        public void It_is_switched_off_in_the_settings()
        {
            using var repo = Shop();
            foreach (var on in new[] { true, false })
            {
                var config = new NexaConfig();
                config.Agent.CodeFlow = on;
                using var app = NexaCoder.Tools.Hosting.AppHost.Create(repo.Root, config, prompt: null);
                Assert.Equal(on, app.Agent.Follow is not null);
            }
        }

        [Theory]
        [InlineData("OrderService 분석해 줘", true)]
        [InlineData("버그 원인 분석해줘", true)]
        [InlineData("OrderService.Place가 어떻게 동작하나요?", true)]
        [InlineData("Explain how OrderService works", true)]
        [InlineData("How is the total worked out?", true)]
        [InlineData("Explain OrderService.Update", true)]
        [InlineData("Explain it. Update the total.", false)]
        [InlineData("분석해서 고쳐 줘", false)]
        [InlineData("OrderService에 로그 추가해 줘", false)]
        [InlineData("Fix the bug in OrderService", false)]
        [InlineData("OrderService 파일을 찾아 줘", false)]
        [InlineData("OrderService에서 동시성이나 성능 문제가 될 수 있는 곳을 찾아 줘", true)]
        [InlineData("OrderService에 버그가 있는지 확인해 줘", true)]
        [InlineData("Find risky places in OrderService", true)]
        [InlineData("Where can OrderService hang?", true)]
        [InlineData("느린 곳을 찾아서 고쳐 줘", false)]
        [InlineData("버그를 찾아서 고쳐 주세요", false)]
        [InlineData("OrderService 성능을 개선해 줘", false)]
        [InlineData("빌드하고 문제가 있으면 알려 줘", false)]
        [InlineData("테스트를 실행하고 문제가 있는지 확인해 줘", false)]
        public void Requests_to_explain_are_told_from_the_others(string request, bool explain) => Assert.Equal(explain, RuleClassifier.AsksToExplain(request));

        [Fact]
        public async Task An_answer_about_classes_that_were_not_read_goes_back_once()
        {
            using var repo = Shop();
            var context = repo.Context();
            var index = new SymbolIndex();
            var flow = new CodeFlow(context, index);
            var check = new UnreadCode(context, index, flow);
            Task<AnswerProblem?> CheckAsync(string answer, string request = "이 서비스를 분석해 줘") => check.CheckAsync(request, answer, Array.Empty<string>(), CancellationToken.None);

            var problem = await CheckAsync("OrderService.Place가 IStock과 OrderPlaced를 쓰고, `Mailer.Thank`가 메일을 보냅니다.");
            Assert.NotNull(problem);
            Assert.Contains("- OrderService: src/OrderService.cs:3", problem!.Note);
            Assert.Contains("- Mailer: src/Mailer.cs:3", problem.Note);
            Assert.Contains("The code of the methods you name:\nsrc/OrderService.cs (lines ", problem.Note);
            Assert.Contains("public void Place", problem.Note);
            Assert.DoesNotContain("IStock:", problem.Note); // told by its name
            Assert.DoesNotContain("OrderPlaced:", problem.Note);
            Assert.Equal(AgentStats.AnswerUnread, problem.Statistic);

            Assert.Null(await CheckAsync("OrderService가 있습니다.")); // only mentioned
            Assert.Null(await CheckAsync("OrderService.Place, Mailer.Thank", "OrderService에 로그 추가해 줘"));

            await flow.FollowAsync("OrderService.Place 설명해 줘", _ => { }, CancellationToken.None);
            Assert.Null(await CheckAsync("OrderService.Place가 Mailer.Thank로 이어집니다."));
            Assert.Contains("- Host:", (await CheckAsync("Host.Start가 연결합니다."))!.Note);
            await new ReadTool().Run(context, new { path = "src/Host.cs" });
            Assert.Null(await CheckAsync("Host.Start가 연결합니다."));
        }

        [Fact]
        public async Task The_code_that_goes_back_with_an_answer_fits_a_small_context()
        {
            using var repo = new TempRepo();
            var body = string.Concat(Enumerable.Range(0, 200).Select(i => $"            Step({i}, \"the temperature of the zone\");\n"));
            repo.Write("Oven.cs", "class Oven\n{\n    public void Heat()\n    {\n" + body + "    }\n    public void Cool()\n    {\n        Fan();\n        Wait();\n    }\n    void Step(int n, string s) { }\n    void Fan() { }\n    void Wait() { }\n}\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            var context = repo.Context(config: config);
            var index = new SymbolIndex();
            var problem = await new UnreadCode(context, index, new CodeFlow(context, index)).CheckAsync("Oven을 분석해 줘", "Oven.Heat가 온도를 올리고 Oven.Cool이 식힙니다.", Array.Empty<string>(), CancellationToken.None);
            Assert.Matches(@"Oven\.cs \(lines 3-\d\d of 3-205\)\n    3\|     public void Heat\(\)", problem!.Note);
            Assert.Contains("Oven.cs (lines 206-210)\n", problem.Note);
            Assert.InRange(NexaCoder.Core.Agent.TokenEstimator.Estimate(problem.Note), 600, 1300);
            Assert.StartsWith("The answer tells about classes that were not read; giving their code to the model", problem.Notice);
        }

        /// <summary>The line an answer named was left out, and the model wrote that the code does not show it.</summary>
        [Fact]
        public async Task The_lines_that_an_answer_names_go_back_with_it()
        {
            using var repo = new TempRepo();
            var body = string.Concat(Enumerable.Range(0, 200).Select(i => i == 150 ? "            Door.Open();\n" : $"            Step({i}, \"the temperature of the zone\");\n"));
            repo.Write("src/Oven.cs", "class Oven\n{\n    public void Heat()\n    {\n" + body + "    }\n    void Step(int n, string s) { }\n}\n");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            var context = repo.Context(config: config);
            var index = new SymbolIndex();
            async Task<string> Note(string answer) => (await new UnreadCode(context, index, new CodeFlow(context, index)).CheckAsync("Oven을 분석해 줘", answer, Array.Empty<string>(), CancellationToken.None))!.Note;

            var note = await Note("Oven.Heat(src/Oven.cs:155)가 문을 엽니다. Oven.Heat는 온도도 올립니다.");
            Assert.Matches(@"src/Oven\.cs \(lines 3-\d\d, 1[34]\d-1[67]\d of 3-205\)\n    3\|     public void Heat\(\)", note);
            Assert.Contains("\n  ...\n", note);
            Assert.Contains("  155|             Door.Open();\n", note);
            Assert.InRange(NexaCoder.Core.Agent.TokenEstimator.Estimate(note), 600, 1300);
            Assert.DoesNotContain("Door.Open", await Note("Oven.Heat가 온도를 올립니다. Oven.Heat는 문도 엽니다."));
        }

        [Theory]
        [InlineData("LOT_READY가 바뀌면 호스트(MES)로 보고가 나갈 때까지 설명해 줘", "Host,MES")]
        [InlineData("OrderService에서 Mailer까지 어떻게 가는지 설명해 줘", "Mailer")]
        [InlineData("Explain what happens until the report goes to the host (MES)", "host,MES")]
        [InlineData("Explain the calls of Press until the lot reaches Mailer", "Mailer")]
        [InlineData("호스트로 가는 길을 분석해 줘", "Host")]
        [InlineData("OrderService의 TC 로그를 분석해 줘", "")]
        [InlineData("호스트가 START를 보내면 어떻게 되는지 설명해 줘", "")]
        public void Knows_where_a_question_ends(string request, string ends) => Assert.Equal(ends, string.Join(",", WayTo.Ends(request)));

        /// <summary>The answer stopped before the class that reports, which the list of calls did not reach.</summary>
        [Fact]
        public async Task Tells_the_way_to_where_the_question_ends()
        {
            var many = string.Concat(Enumerable.Range(0, 12).Select(i => $"        Part{i}(lot);\n"));
            var parts = string.Concat(Enumerable.Range(0, 12).Select(i => $"    void Part{i}(string lot)\n    {{\n        Log.Write(lot);\n        Deep{i}(lot);\n    }}\n    void Deep{i}(string lot) {{ Log.Write(lot); }}\n"));
            using var repo = Repo(("Press.cs", "public class Press\n{\n    readonly MesReport _report = new MesReport();\n    public void On_LOT_READY(string lot)\n    {\n        Log.Write(lot);\n" + many + "        Carry(lot);\n    }\n" + parts +
                    "    void Carry(string lot)\n    {\n        if (lot.Length > 3) _report.LotArrived(lot);\n        else _report.LotRefused(lot);\n        Leave(lot);\n    }\n    void Leave(string lot) { _report.LotGone(lot); }\n}\n"),
                ("MesReport.cs", "public class MesReport\n{\n    public void LotArrived(string lot)\n    {\n        Log.Write(lot);\n        Queue(lot);\n    }\n    public void LotRefused(string lot) { }\n    public void LotGone(string lot) { }\n    void Queue(string lot) { SendEvent(lot); }\n    void SendEvent(string lot) { }\n}\n"),
                ("Log.cs", "public static class Log\n{\n    public static void Write(string text) { SendToFile(text); }\n    static void SendToFile(string text) { }\n}\n"));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            async Task<string> Note(string request) => (await new CodeFlow(repo.Context(config: config), new SymbolIndex()).FollowAsync(request, _ => { }, CancellationToken.None))!.Note;

            var note = await Note("Press.On_LOT_READY에서 호스트(MES)로 보고가 나갈 때까지 설명해 줘");
            Assert.Contains("- the shortest way to where the question ends: Press.On_LOT_READY (Press.cs:4) -> Press.Carry (Press.cs:93) -> MesReport.LotArrived (MesReport.cs:3) -> MesReport.Queue (MesReport.cs:10) -> MesReport.SendEvent (MesReport.cs:11)\n" +
                "- the shortest way to where the question ends: Press.On_LOT_READY -> Press.Carry -> Press.Leave (Press.cs:99) -> MesReport.LotGone (MesReport.cs:9)\n" +
                "- the shortest way to where the question ends: Press.On_LOT_READY -> Press.Carry -> MesReport.LotRefused (MesReport.cs:8)\n", note);
            Assert.Contains("    4|     public void On_LOT_READY(string lot)", note); // its code still fits
            Assert.DoesNotContain("the question ends", await Note("Press.On_LOT_READY를 설명해 줘"));
            Assert.DoesNotContain("the question ends", await Note("Press.On_LOT_READY에서 ERP로 보고가 나갈 때까지 설명해 줘")); // there is none
        }

        [Theory]
        [InlineData("설비가 응답하지 않으면 어떻게 되는지 설명해 줘", true)]
        [InlineData("서버에서 답이 안 오면 어떻게 되나요?", true)]
        [InlineData("응답이 없을 때 처리를 알려 줘", true)]
        [InlineData("Commands.Run의 타임아웃을 설명해 줘", true)]
        [InlineData("Explain what happens when the oven does not answer", true)]
        [InlineData("What does Commands.Run do if there is no response?", true)]
        [InlineData("Explain the time limit of Commands.Run", true)]
        [InlineData("응답 메시지를 만드는 순서를 설명해 줘", false)]
        [InlineData("Explain how the response is built", false)]
        public void Knows_a_question_about_an_answer_that_does_not_come(string request, bool asks) => Assert.Equal(asks, NexaCoder.Core.Tools.Routing.RuleClassifier.AsksAboutNoAnswer(request));

        /// <summary>The method that refuses the command after 40 seconds is only handed to a timer; the answer told nothing of it.</summary>
        [Fact]
        public async Task Tells_what_happens_when_no_answer_comes()
        {
            using var repo = Repo(("Commands.cs", "using System.Threading;\npublic class Commands\n{\n    readonly Timers _timers = new Timers();\n    public void Run(string name)\n    {\n        if (name == Names.START) Begin(name);\n    }\n    void Begin(string name) { Prepare(name); }\n" +
                    "    void Prepare(string name)\n    {\n        Timer timer = _timers.Get(Names.START);\n        if (timer == null)\n        {\n            timer = new Timer(Refuse);\n            timer.Change(40 * 1000, 0);\n            _timers.Add(Names.START, timer);\n        }\n    }\n" +
                    "    void Refuse(object state)\n    {\n        _timers.Remove(Names.START);\n        Reply(\"NACK\");\n    }\n    void Reply(string code) { }\n}\n"),
                ("Names.cs", "public static class Names\n{\n    public const string START = \"START\";\n    public const int Patience = 5 * 1000;\n}\n"),
                ("Timers.cs", "using System.Threading;\npublic class Timers\n{\n    public Timer Get(string name) => null;\n    public void Add(string name, Timer timer) { }\n    public void Remove(string name) { }\n}\n"),
                ("Watch.cs", "using System.Threading;\npublic class Watch\n{\n    Timer _beat;\n    readonly ManualResetEvent _done = new ManualResetEvent(false);\n    public void Open()\n    {\n        _beat = new Timer(Beat, null, 1000, 1000);\n        _done.WaitOne(Names.Patience);\n        _done.WaitOne();\n    }\n    void Beat(object state) { }\n}\n"),
                ("Oven.cs", "public class Oven\n{\n    public void Heat()\n    {\n        var timer = new System.Timers.Timer(3000.0) { AutoReset = false };\n        timer.Elapsed += (s, e) => Cool();\n        timer.Start();\n    }\n    void Cool() { }\n}\n"));
            async Task<string> Note(string request) => (await new CodeFlow(repo.Context(), new SymbolIndex()).FollowAsync(request, _ => { }, CancellationToken.None))!.Note;

            var note = await Note("Commands.Run이 START를 처리하는 순서와 설비가 응답하지 않으면 어떻게 되는지 설명해 줘");
            Assert.Contains("- a time limit on the way Commands.Run (Commands.cs:5) -> Commands.Begin (Commands.cs:9) -> Commands.Prepare (Commands.cs:10): line 15 starts a timer of 40 s; " +
                "when that time is over, Commands.Refuse (Commands.cs:20) runs, which calls Timers.Remove, Commands.Reply\n", note);
            Assert.Contains("   20|     void Refuse(object state)", note);
            Assert.DoesNotContain("Watch.Open", note); // nothing leads there

            note = await Note("Watch.Open에서 응답이 없으면 어떻게 되는지 설명해 줘");
            Assert.Contains("- a time limit in Watch.Open (Watch.cs:6): line 9 waits at most 5 s (Names.Patience) (_done.WaitOne(Names.Patience))\n", note);
            Assert.Contains("line 8 starts a timer of 1 s, then every 1 s; when that time is over, Watch.Beat (Watch.cs:12) runs\n", note);
            Assert.DoesNotContain("line 10", note); // waits for ever

            Assert.Contains("line 5 starts a timer of 3 s; when that time is over, Oven.Cool (Oven.cs:9) runs\n", await Note("Oven.Heat의 타이머를 설명해 줘"));
            Assert.DoesNotContain("a time limit", await Note("Commands.Run이 START를 처리하는 순서를 설명해 줘"));
        }

        // Host asks the device to load a lot and waits: the request goes out through a name that is put together, the answer comes in by another method.
        static TempRepo Loader() => Repo(
            ("Host.cs", "using System.Threading;\npublic class Host\n{\n    readonly Link _link = new NetLink();\n    public void Begin(string lot)\n    {\n        Prepare(lot);\n        Timer timer = Timers.Get(Names.LOAD);\n        if (timer == null)\n        {\n            timer = new Timer(Refuse);\n" +
                "            timer.Change(30 * 1000, 0);\n            Timers.Add(Names.LOAD, timer);\n        }\n    }\n    void Prepare(string lot) { _link.Execute(\"Load\", lot); }\n    void Refuse(object state)\n    {\n        Timers.Remove(Names.LOAD);\n        Reply(\"NACK\");\n    }\n    public void Reply(string code) { SendMessage(code); }\n    void SendMessage(string text) { }\n}\n"),
            ("Names.cs", "public static class Names\n{\n    public const string LOAD = \"LOAD\";\n    public const string LOAD_WAIT = \"LOAD_WAIT\";\n}\n"),
            ("Timers.cs", "using System.Threading;\npublic static class Timers\n{\n    public static Timer Get(string name) => null;\n    public static void Add(string name, Timer timer) { }\n    public static void Remove(string name) { }\n}\n"),
            ("Link.cs", "public class Link\n{\n    public virtual void Execute(string name, string lot) { }\n}\n"),
            ("NetLink.cs", "public class NetLink : Link\n{\n    string _kind;\n    public override void Execute(string name, string lot)\n    {\n        object target = null;\n        string prefix = null;\n        if (_kind == \"NET\") { prefix = \"NET_\"; target = new Device(); }\n        else if (_kind.StartsWith(\"COM\")) prefix = \"COM_\";\n" +
                "        if (prefix == null) throw new System.InvalidOperationException();\n        var method = target.GetType().GetMethod(prefix + name);\n        method.Invoke(target, new object[] { lot });\n    }\n}\n"),
            ("Device.cs", "public class Device\n{\n    readonly Host _host = new Host();\n    public void NET_Load(string lot)\n    {\n        if (lot == null) NET_CANCEL(lot);\n        else NET_LOAD(lot);\n    }\n    void NET_CANCEL(string lot) { WriteBlock(lot); }\n    void NET_LOAD(string lot) { WriteBlock(lot); }\n    public void COM_Load(string lot) { }\n    public void NET_LOAD_RESULT(string value)\n    {\n        if (value == \"1\") Loaded(value);\n    }\n" +
                "    void Loaded(string value)\n    {\n        Timers.Remove(Names.LOAD);\n        _host.Reply(\"ACK\");\n    }\n    void WriteBlock(string lot) { }\n    void Idle() { Timers.Remove(Names.LOAD_WAIT); }\n}\n"));

        /// <summary>"What happens when START comes" ended where the wait begins: no call leads from there to the code that takes the answer.</summary>
        [Fact]
        public async Task Tells_where_the_request_goes_and_where_the_answer_comes_in()
        {
            using var repo = Loader();
            var note = await NoteOf(repo, "Host.Begin이 LOAD를 처리하는 순서와 설비가 응답하지 않으면 어떻게 되는지 설명해 줘");
            Assert.Contains("- a time limit in Host.Begin (Host.cs:5): line 11 starts a timer of 30 s; when that time is over, Host.Refuse (Host.cs:17) runs, which calls Timers.Remove, Host.Reply\n" +
                "  the request goes out by Host.Begin -> Host.Prepare (Host.cs:16) -> Device.NET_Load (Device.cs:4) -> Device.NET_LOAD (Device.cs:10) -> Device.WriteBlock (Device.cs:21)\n" +
                "  when the answer comes in time, Device.Loaded (Device.cs:16), called by Device.NET_LOAD_RESULT (Device.cs:12), ends that wait and calls Timers.Remove, Host.Reply\n", note);
            Assert.Contains("|     void Refuse(object state)", note);
            Assert.Contains("|     void Loaded(string value)", note);

            // The flow goes on where the answer comes in, also when nobody asked for the time limit.
            note = await NoteOf(repo, "Host.Begin이 LOAD를 처리하는 순서를 설명해 줘");
            Assert.Contains("  when the answer comes in time, Device.Loaded (Device.cs:16)", note);
            Assert.Contains("|     void Loaded(string value)", note);
        }

        [Fact]
        public async Task A_wait_for_an_event_ends_where_it_is_set()
        {
            using var repo = Repo(("Reader.cs", "using System.Threading;\npublic class Reader\n{\n    readonly ManualResetEvent _done = new ManualResetEvent(false);\n    readonly Port _port = new Port();\n    Timer _late;\n    public string Read()\n    {\n        _port.Send(\"READ\");\n        return _done.WaitOne(2 * 1000) ? \"ok\" : null;\n    }\n" +
                    "    void OnReceived(string text) { _done.Set(); }\n    public void Watch() { _late = new Timer(Warn, null, 5000, Timeout.Infinite); }\n    void Warn(object state) { }\n    void OnAlive() { _late?.Dispose(); }\n    public void Dispose() { _done.Set(); _late.Dispose(); }\n}\n"),
                ("Port.cs", "public class Port\n{\n    public void Send(string text) { }\n}\n"),
                ("Other.cs", "using System.Threading;\npublic class Other\n{\n    readonly ManualResetEvent _done = new ManualResetEvent(false);\n    void OnReceived() { _done.Set(); }\n}\n"));
            Assert.Contains("- a time limit in Reader.Read (Reader.cs:7): line 10 waits at most 2 s (_done.WaitOne(2 * 1000))\n  the request goes out by Reader.Read -> Port.Send (Port.cs:3)\n" +
                "  when the answer comes in time, Reader.OnReceived (Reader.cs:12) ends that wait\n", await NoteOf(repo, "Reader.Read가 어떻게 동작하는지 설명해 줘"));
            Assert.Contains("- a time limit in Reader.Watch (Reader.cs:13): line 13 starts a timer of 5 s; when that time is over, Reader.Warn (Reader.cs:14) runs\n  when the answer comes in time, Reader.OnAlive (Reader.cs:15) ends that wait\n",
                await NoteOf(repo, "Reader.Watch가 어떻게 동작하는지 설명해 줘"));
        }

        // The same with tasks: who asks waits for a source that lies in a dictionary, who reads from the line takes it out there.
        static TempRepo Asking() => Repo(
            ("Client.cs", "using System;\nusing System.Threading.Tasks;\npublic class Client\n{\n    readonly Requests _requests = new Requests();\n    readonly Line _line = new Line();\n    public async Task<string> AskAsync(int id, string text)\n    {\n        var reply = _requests.WaitAsync(id, TimeSpan.FromSeconds(45));\n" +
                "        await _line.SendAsync(text);\n        return await reply;\n    }\n    public void OnFrame(int id, string text) { _requests.Complete(id, text); }\n}\n"),
            ("Line.cs", "using System.Threading.Tasks;\npublic class Line\n{\n    public Task SendAsync(string text) => Task.CompletedTask;\n}\n"),
            ("Requests.cs", "using System;\nusing System.Collections.Concurrent;\nusing System.Threading.Tasks;\npublic class Requests\n{\n    readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _open = new();\n    public async Task<string> WaitAsync(int id, TimeSpan limit)\n    {\n" +
                "        var source = new TaskCompletionSource<string>();\n        _open[id] = source;\n        var timer = Task.Delay(limit);\n        if (await Task.WhenAny(source.Task, timer) == timer) throw new TimeoutException();\n        return await source.Task;\n    }\n" +
                "    public void Complete(int id, string text)\n    {\n        if (_open.TryRemove(id, out var source)) source.TrySetResult(text);\n    }\n    public void Dispose()\n    {\n        foreach (var one in _open) one.Value.TrySetResult(null);\n    }\n}\n"));

        /// <summary>Only the timers of older code were known: in code with tasks nothing was said about either end.</summary>
        [Fact]
        public async Task An_answer_that_completes_a_task_ends_the_wait_too()
        {
            using var repo = Asking();
            Assert.Contains("- a time limit on the way Client.AskAsync (Client.cs:7) -> Requests.WaitAsync (Requests.cs:7): line 12 waits at most `limit` for source.Task; when that time is over, it throws TimeoutException\n" +
                "  the request goes out by Client.AskAsync -> Line.SendAsync (Line.cs:4)\n" +
                "  when the answer comes in time, Requests.Complete (Requests.cs:15), called by Client.OnFrame (Client.cs:13), ends that wait\n", await NoteOf(repo, "Client.AskAsync는 어떻게 동작하고 답이 오지 않으면 어떻게 돼?"));
        }

        /// <summary>Each way to wait with an end, and what is no such wait.</summary>
        [Theory]
        [InlineData("await _done.Task.WaitAsync(TimeSpan.FromSeconds(3));", "waits at most 3 s (_done.Task.WaitAsync(TimeSpan.FromSeconds(3))); when that time is over, it throws TimeoutException", true)]
        [InlineData("await Task.WhenAny(Task.Delay(2000), _done.Task);", "waits at most 2 s for _done.Task", true)]
        [InlineData("var wake = _done; await Task.WhenAny(wake.Task, _clock.DelayAsync(_limit, default));", "waits at most `_limit` for wake.Task", true)]
        [InlineData("await Task.Delay(_ms); _done.TrySetException(new LateException());", "lets the wait fail after `_ms` ms (_done.TrySetException); when that time is over, it throws LateException", true)]
        [InlineData("using var stop = new CancellationTokenSource(_limit); await RunAsync(stop.Token);", "cancels after `_limit` (new CancellationTokenSource(_limit))", false)]
        [InlineData("await _done.Task.WaitAsync(token);", null, false)]
        [InlineData("await Task.WhenAny(_done.Task, Task.Delay(Timeout.Infinite, token));", null, false)]
        [InlineData("while (true) { await Task.Delay(500); } _done.TrySetException(new LateException());", null, false)]
        [InlineData("await _gate.WaitAsync(_limit); _gate.Release();", "waits at most `_limit` (_gate.WaitAsync(_limit))", false)]
        public async Task Knows_the_ways_to_wait_with_a_time(string wait, string? said, bool ends)
        {
            using var repo = Repo(("Job.cs", "using System;\nusing System.Threading;\nusing System.Threading.Tasks;\npublic class Job\n{\n    TaskCompletionSource<bool> _done = new();\n    readonly SemaphoreSlim _gate = new(1, 1);\n    readonly Clock _clock = new Clock();\n    readonly TimeSpan _limit;\n    readonly int _ms;\n" +
                "    public async Task StartAsync(CancellationToken token)\n    {\n        " + wait + "\n    }\n    void OnReady() { _done.TrySetResult(true); }\n    void Other() { _gate.Release(); }\n    Task RunAsync(CancellationToken token) => Task.CompletedTask;\n}\n"),
                ("Clock.cs", "using System;\nusing System.Threading;\nusing System.Threading.Tasks;\npublic class Clock\n{\n    public Task DelayAsync(TimeSpan time, CancellationToken token) => Task.Delay(time, token);\n}\n"));
            var note = await NoteOf(repo, "Job.StartAsync는 답이 오지 않으면 어떻게 돼?");
            if (said is null) Assert.DoesNotContain("a time limit", note);
            else Assert.Contains($"- a time limit in Job.StartAsync (Job.cs:11): line 13 {said}\n", note);
            Assert.Equal(ends, note.Contains("  when the answer comes in time, Job.OnReady (Job.cs:15) ends that wait\n"));
        }

        /// <summary>Long names in what was told about the time left no room for the calls, and then nothing at all was said about the code.</summary>
        [Fact]
        public async Task What_is_told_about_the_time_leaves_room_for_the_calls()
        {
            string Long(string name) => name + new string('x', 450);
            var steps = Enumerable.Range(1, 3).Select(i => $"    void {Long("Ask" + i)}()\n    {{\n        Timers.Add(\"K{i}\", new System.Threading.Timer({Long("Late" + i)}, null, {i}000, -1));\n        Send{Long("" + i)}();\n    }}\n    void Send{Long("" + i)}() {{ }}\n" +
                $"    void {Long("Late" + i)}(object state) {{ }}\n    void {Long("Answer" + i)}() {{ Timers.Remove(\"K{i}\"); }}\n");
            using var repo = Repo(("Host.cs", "public class Host\n{\n    public void Begin() { " + string.Concat(Enumerable.Range(1, 3).Select(i => Long("Ask" + i) + "(); ")) + "}\n" + string.Concat(steps) + "}\n"),
                ("Timers.cs", "public static class Timers\n{\n    public static void Add(string name, object timer) { }\n    public static void Remove(string name) { }\n}\n"));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            var note = (await new CodeFlow(repo.Context(config: config), new SymbolIndex()).FollowAsync("Host.Begin은 답이 오지 않으면 어떻게 돼?", _ => { }, CancellationToken.None))!.Note;
            Assert.Contains("starts a timer of 1 s", note);
            Assert.Contains("\n- Host.Begin (Host.cs:3)", note);
            Assert.Contains("The code of these places", note);
        }

        static async Task<string> NoteOf(TempRepo repo, string request) => (await new CodeFlow(repo.Context(), new SymbolIndex()).FollowAsync(request, _ => { }, CancellationToken.None))!.Note;

        const string Forgets = "using System;\npublic class Batch { public string[] Items; public string[] Rows; public Batch[] Children; }\npublic class Log { public static void Error(string text) { } public static void Error(Exception error) { } }\npublic class Intake\n{\n";

        /// <summary>What only shows when the whole class is read: values nobody looks at, methods nobody calls, errors without their place.</summary>
        [Theory]
        [InlineData("public void Take(Batch batch) { Use(batch.Items[0]); }", "Intake.Take (Intake.cs:6): only the first of batch.Items is used: when several come at once, nobody looks at the others")]
        [InlineData("public void Take(Batch batch) { if (batch.Children[0] == null) return; Use(batch.Children[0].Items); }", "Intake.Take (Intake.cs:6): only the first of batch.Children is used")]
        [InlineData("public void Take(Batch batch) { foreach (var one in batch.Items) Use(one); Use(batch.Items[0]); }", null)]
        [InlineData("public void Take(Batch batch) { if (batch.Items.Length != 1) throw new Exception(); Use(batch.Items[0]); }", null)]
        [InlineData("public void Take(Batch batch) { Use(batch.Items[0]); Use(batch.Items[1]); }", null)]
        [InlineData("public void Take(Batch batch) { Use(batch.Rows[0]); }", null)]
        [InlineData("public void Take(Batch batch) { batch.Items[0] = \"a\"; Use(batch); }", null)]
        [InlineData("public void Take(string text) { Use(text.Split(',')[0]); }", null)]
        [InlineData("public void Take(string text) { try { Use(text); } catch (Exception ex) { Log.Error(ex.Message); } }", "Intake.Take (Intake.cs:6): of an error only the message is kept, not where it came from")]
        [InlineData("public void Take(string text) { try { Use(text); } catch (Exception ex) { Log.Error(ex); } }", null)]
        [InlineData("public void Take(string text) { try { Use(text); } catch (Exception ex) { Log.Error(ex.Message); throw; } }", null)]
        [InlineData("public void Take(string text) { Use(text); }\n    void Replay(string text) { Use(text); }", "nothing in the code (tests left out) calls or names Intake.Replay (Intake.cs:7): what it does never happens")]
        [InlineData("public void Take(string text) { Use(text); }\n    public void Replay(string text) { Use(text); }", null)]
        [InlineData("public void Take(string text) { Use(text); }\n    [Obsolete] void Replay(string text) { Use(text); }", null)]
        [InlineData("public void Take(string text) { Use(text); Call(\"Replay\"); }\n    void Call(string name) { Use(name); }\n    void Replay(string text) { Use(text); }", null)]
        public async Task Finds_what_was_forgotten(string code, string? said)
        {
            using var repo = Repo(("Intake.cs", Forgets + "    " + code + "\n    void Use(object value) { }\n}\n"), ("Program.cs", "public class Program\n{\n    static void Main() { new Intake().Take(null); }\n}\n"));
            var note = await NoteOf(repo, "Intake 클래스의 문제점을 찾아 줘");
            if (said is null) Assert.DoesNotContain("What stands out", note);
            else Assert.Contains("- " + said, note);
        }

        /// <summary>A library calls it through its interface, or the running program finds it by its name: then nobody can say that it is never called.</summary>
        [Fact]
        public async Task A_method_that_may_be_called_from_outside_is_not_called_forgotten()
        {
            using var repo = Repo(("Worker.cs", "using System.Collections;\nclass Worker : IEnumerator\n{\n    public object Current => null;\n    public bool MoveNext() => false;\n    public void Reset() { }\n}\n"),
                ("Tags.cs", "public class Tags\n{\n    public void NET_LOAD() { }\n    public void Raise(string tag) { GetType().GetMethod(tag).Invoke(this, null); }\n    void Lost() { }\n}\n"));
            Assert.DoesNotContain("nothing in the code", await NoteOf(repo, "Worker 클래스의 문제점을 찾아 줘"));
            var note = await NoteOf(repo, "Tags 클래스의 문제점을 찾아 줘");
            Assert.Contains("nothing in the code (tests left out) calls or names Tags.Lost (Tags.cs:5): what it does never happens", note);
        }

        /// <summary>What no project file says: the one object of a class, the place that chooses a class, the files with settings.</summary>
        [Fact]
        public async Task The_overview_names_what_holds_the_program_together()
        {
            using var repo = Repo(("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>"),
                ("Program.cs", "public class Program\n{\n    static void Main(string[] args) { Store.Instance.Load(\"a\"); Machine.Create(args[0]).Run(); }\n}\n"),
                ("Store.cs", "public class Store\n{\n    public static readonly Store Instance = new Store();\n    public void Load(string line) { Read($\"Settings\\\\{line}.json\"); }\n    void Read(string file) { }\n}\n"),
                ("Machine.cs", "public abstract class Machine\n{\n    public abstract void Run();\n    public static Machine Create(string kind)\n    {\n        switch (kind)\n        {\n            case \"A\": return new Press();\n            case \"B\": return new Oven();\n            default: return new Belt();\n        }\n    }\n}\n"),
                ("Press.cs", "public class Press : Machine { public override void Run() { Store.Instance.Load(\"p\"); } }\n"),
                ("Oven.cs", "public class Oven : Machine { public override void Run() { Store.Instance.Load(\"o\"); } }\n"),
                ("Belt.cs", "public class Belt : Machine { public override void Run() { } }\n"));
            var note = await NoteOf(repo, "이 프로그램의 전체 구조를 설명해 줘");
            Assert.Contains("- only one object of each, used all over: Store (Store.cs:3, by 3 files)", note);
            Assert.Contains("- chooses the class when the program runs: Machine.Create (Machine.cs:4) makes one of 3 classes of Machine (Press, Oven, Belt) by `kind`", note);
            Assert.Contains("- files it reads settings or data from: Settings\\<line>.json (Store.Load, Store.cs:4)", note);
            Assert.EndsWith("The answer tells, with the names, files and lines from above: (1) where it starts, and what is set up in which order; (2) what the projects are for: one line for each important one, without its size and its classes; " +
                "(3) the objects there is only one of; (4) where the class is chosen when the program runs; (5) which files the settings come from.", note);
        }

        const string Library = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\Core\\Core.csproj\" /></ItemGroup></Project>";

        /// <summary>A line with a class that takes in the events, three drivers in projects of their own, and an old folder.</summary>
        static TempRepo Plant()
        {
            var repo = Repo(("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"),
                ("Core/IDriver.cs", "public interface IDriver\n{\n    event System.Action Changed;\n    event System.Action Connected;\n    event System.Action<string> Received;\n}\n"),
                ("App/App.csproj", "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><Compile Include=\"Program.cs\" /><Compile Include=\"Center.cs\" /></ItemGroup><ItemGroup><ProjectReference Include=\"..\\Core\\Core.csproj\" /></ItemGroup></Project>"),
                ("App/Program.cs", "public class Program\n{\n    static void Main() { new Center().Start(new TcpDriver()); }\n}\n"),
                ("App/Center.cs", "public class Center\n{\n    public void Start(IDriver driver)\n    {\n        driver.Changed += OnChanged;\n        driver.Connected += OnConnected;\n        driver.Received += OnReceived;\n    }\n    void OnChanged() { }\n    void OnConnected() { }\n    void OnReceived(string line)\n    {\n        System.Console.WriteLine(line);\n    }\n}\n"),
                ("App/Old/Center.cs", "public class Center { public void Start() { } }\n"), ("App/Old/Line.cs", "public class Line { }\n"));
            foreach (var name in new[] { "Tcp", "Serial", "Plc" })
            {
                repo.Write($"{name}/{name}.csproj", Library);
                repo.Write($"{name}/{name}Driver.cs", $"public class {name}Driver : IDriver\n{{\n    public event System.Action Changed;\n    public event System.Action Connected;\n    public event System.Action<string> Received;\n{string.Concat(Enumerable.Range(0, name == "Plc" ? 24 : 0).Select(i => $"    void {(i % 2 == 0 ? "READ_" : "WRITE_")}Block{i}() {{ }}\n"))}}}\n");
            }

            return repo;
        }

        [Fact]
        public async Task The_overview_names_the_center_the_projects_of_one_kind_and_what_is_left_out()
        {
            using var repo = Plant();
            var note = await NoteOf(repo, "이 프로그램의 전체 구조를 설명해 줘");
            Assert.Contains("- the events of the other parts come together in Center: OnReceived (Received, App/Center.cs:11), OnChanged (Changed, Center.cs:9), OnConnected (Connected, Center.cs:10)\n", note);
            Assert.Contains("- projects of one kind, each with a class for IDriver (Core/IDriver.cs:1): Plc, Serial, Tcp\n", note);
            Assert.Contains("- no part of the program, as no project compiles it: App/Old/ (2 files)\n", note);
            Assert.Contains("; methods begin with READ_, WRITE_;", note);
            Assert.DoesNotContain("(Not followed", note);
        }

        /// <summary>The note says where the events come together, and that an answer has to tell it: naming it is no claim about code that was not read.</summary>
        [Fact]
        public async Task What_the_overview_told_does_not_come_back_as_unread()
        {
            using var repo = Plant();
            repo.Write("App/Report.cs", "public class Report\n{\n    public void Print() { System.Console.WriteLine(1); }\n}\n");
            repo.Write("App/Program.cs", "public class Program\n{\n    static void Main() { }\n}\n"); // so neither the code of Center nor its calls go with the note
            var project = repo.Read("App/App.csproj");
            repo.Write("App/App.csproj", project.Replace("<Compile Include=\"Center.cs\" />", "<Compile Include=\"Center.cs\" /><Compile Include=\"Report.cs\" />"));
            var context = repo.Context();
            var index = new SymbolIndex();
            const string request = "이 프로그램의 전체 구조를 설명해 줘";
            async Task<string?> Unread(CodeFlow flow, string answer) => (await new UnreadCode(context, index, flow).CheckAsync(request, answer, Array.Empty<string>(), CancellationToken.None))?.Notice;

            var before = new CodeFlow(context, index);
            Assert.Contains("- Center: App/Center.cs:1", await Unread(before, "`Center.OnReceived`(`Center.cs:11`)가 받습니다."));
            Assert.Null(await Unread(before, "`Report`(`App/Report.cs:1`, `Report.cs`)도 있습니다.")); // a file is no second time

            var flow = new CodeFlow(context, index);
            await flow.FollowAsync(request, _ => { }, CancellationToken.None);
            Assert.Contains("OnReceived (Received, App/Center.cs:11)", flow.Facts[0].Line);
            Assert.Null(await Unread(flow, "이벤트는 `Center`에 모입니다. `Center`가 중심입니다."));
            Assert.Null(await Unread(flow, "`Center.OnReceived`와 `Center.OnChanged`가 받습니다."));
            Assert.Contains("- Center: App/Center.cs:1", await Unread(flow, "`Center.Start`가 드라이버를 엽니다."));
            Assert.Contains("- Report: App/Report.cs:1", await Unread(flow, "`Report.Print`가 출력합니다. `Report`는 보고서입니다."));

            // What the list of calls shows is known too; for a question about one class its code has to be read.
            repo.Write("App/Program.cs", "public class Program\n{\n    static void Main() { new Report().Print(); }\n}\n");
            flow = new CodeFlow(context, index);
            await flow.FollowAsync(request, _ => { }, CancellationToken.None);
            Assert.Contains(flow.Named, words => words.Contains("Report") && words.Contains("Print"));
            await flow.FollowAsync("Center.Start를 설명해 줘", _ => { }, CancellationToken.None);
            Assert.Empty(flow.Named);
        }

        [Fact]
        public async Task Libraries_without_a_program_have_an_overview_too()
        {
            using var repo = Repo(("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"), ("Core/Oven.cs", "public class Oven\n{\n}\n"));
            var flow = new CodeFlow(repo.Context(), new SymbolIndex());
            var note = await flow.FollowAsync("이 저장소의 전체 구조를 설명해 줘", _ => { }, CancellationToken.None);
            Assert.False(note!.HasCode);
            Assert.Contains("- Core (Core/Core.csproj): library, 3 lines; largest classes: Oven", note.Note);
            Assert.Equal("The answer tells, with the names, files and lines from above: (1) what the projects are for: one line for each important one, without its size and its classes.", note.Answer);
        }

        /// <summary>"if (a) list.Add(new A());" three times makes all of them, and chooses none.</summary>
        [Theory]
        [InlineData("if (kind == \"A\") return new Press(); if (kind == \"B\") return new Oven(); return new Belt();", true)]
        [InlineData("if (kind == \"A\") one = new Press(); else if (kind == \"B\") one = new Oven(); else one = new Belt(); return one;", true)]
        [InlineData("if (kind != \"A\") all.Add(new Press()); if (kind != \"B\") all.Add(new Oven()); if (kind != \"C\") all.Add(new Belt()); return null;", false)]
        public async Task Only_one_of_several_is_a_choice(string code, bool chooses)
        {
            using var repo = Repo(("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>"),
                ("Program.cs", "public class Program\n{\n    static void Main(string[] args) { Machine.Create(args[0]); }\n}\n"),
                ("Machine.cs", "public abstract class Machine\n{\n    static readonly List<Machine> all = new();\n    public static Machine Create(string kind) { Machine one = null; " + code + " }\n}\npublic class Press : Machine { }\npublic class Oven : Machine { }\npublic class Belt : Machine { }\n"));
            Assert.Equal(chooses, (await NoteOf(repo, "이 프로그램의 전체 구조를 설명해 줘")).Contains("chooses the class when the program runs: Machine.Create"));
        }

        [Fact]
        public async Task What_an_answer_about_the_whole_leaves_out_is_told_below_it()
        {
            using var repo = Plant();
            var context = repo.Context();
            var index = new SymbolIndex();
            var flow = new CodeFlow(context, index);
            var names = new AnswerNames(context, index) { Facts = () => flow.Facts };
            const string request = "이 프로그램의 전체 구조를 설명해 줘";
            var followed = await flow.FollowAsync(request, _ => { }, CancellationToken.None);
            Assert.StartsWith("The answer tells, ", followed!.Answer);

            var seen = await names.LookAsync(request, "Program.Main에서 시작하고 Center가 장비 이벤트를 받습니다. 드라이버는 IDriver를 구현합니다.", CancellationToken.None);
            Assert.Equal("NexaCoder found this in the code too, and the answer does not tell it:\n- the events of the other parts come together in Center: OnReceived (Received, App/Center.cs:11), OnChanged (Changed, Center.cs:9), OnConnected (Connected, Center.cs:10)\n" +
                "- no part of the program, as no project compiles it: App/Old/ (2 files)", seen);
            Assert.Null(await names.LookAsync(request, "Center.OnReceived가 받고, IDriver가 셋이며, Old 폴더는 빌드되지 않습니다.", CancellationToken.None));

            // The next question is about one class: nothing of the whole belongs to it.
            Assert.Null((await flow.FollowAsync("Center.Start를 설명해 줘", _ => { }, CancellationToken.None))!.Answer);
            Assert.Null(await names.LookAsync("Center.Start를 설명해 줘", "Start는 이벤트를 연결합니다.", CancellationToken.None));
        }

        /// <summary>An answer that named Log.Write went back to the model for the code of the log.</summary>
        [Theory]
        [InlineData(25, false)]
        [InlineData(3, true)]
        public async Task A_helper_that_is_called_everywhere_need_not_be_read(int calls, bool asked)
        {
            using var repo = Repo(("Log.cs", "public static class Log\n{\n    public static void Write(string text)\n    {\n        var line = text.Trim();\n        System.Console.WriteLine(line);\n    }\n}\n"),
                ("Oven.cs", "public class Oven\n{\n    public void Heat()\n    {\n        Log.Write(\"on\");\n    }\n}\n"));
            for (int i = 1; i < calls; i++) repo.Write($"Part{i}.cs", $"public class Part{i}\n{{\n    public void Run()\n    {{\n        Log.Write(\"{i}\");\n    }}\n}}\n");
            var context = repo.Context();
            var index = new SymbolIndex();
            var flow = new CodeFlow(context, index);
            var problem = await new UnreadCode(context, index, flow).CheckAsync("Oven.Heat 분석해 줘", "Oven.Heat는 Log.Write로 기록합니다.", Array.Empty<string>(), CancellationToken.None);
            Assert.Contains("- Oven: ", problem!.Notice);
            Assert.Equal(asked, problem.Notice.Contains("- Log: "));
        }

        [Fact]
        public async Task The_agent_answers_from_the_code_and_reads_what_it_only_named()
        {
            using var repo = Shop();
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var index = new SymbolIndex();
            var llm = new ScriptedLlm().ThenAnswer("OrderService.Place가 Host.Start에서 연결됩니다.").ThenCall("read", new { path = "src/Host.cs" }).ThenAnswer("Host.Start는 Mailer를 연결합니다.");
            var flow = new CodeFlow(context, index);
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""))
            {
                Follow = flow.FollowAsync,
                CheckAnswer = new UnreadCode(context, index, flow).CheckAsync,
            };

            var result = await agent.RunAsync("OrderService.Place 분석해 줘", new NullAgentObserver(), CancellationToken.None);
            Assert.Equal("Host.Start는 Mailer를 연결합니다.", result.FinalText);
            var texts = llm.Requests[0].Messages.Select(m => m.Content).ToList();
            Assert.Contains(texts, t => t.Contains(CodeFlow.Header));
            Assert.EndsWith("OrderService.Place 분석해 줘", texts.Last());
            Assert.Contains("- Host: src/Host.cs:3", llm.Requests[1].Messages.Last().Content);
            Assert.Equal(1, context.Stats[AgentStats.RequestFlow]);
            Assert.Equal(1, context.Stats[AgentStats.AnswerUnread]);
        }
    }
}
