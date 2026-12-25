using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Bindings and resources that lead nowhere: the build accepts them, and the window stays empty or does not open.</summary>
    public class XamlNamesTests
    {
        const string Project = "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n" +
            "  <PropertyGroup><TargetFrameworkVersion>v4.8</TargetFrameworkVersion><LangVersion>9.0</LangVersion></PropertyGroup>\n" +
            "  <ItemGroup>\n    <Reference Include=\"PresentationFramework\" />\n    <Reference Include=\"PresentationCore\" />\n    <Reference Include=\"WindowsBase\" />\n    <Reference Include=\"System.Xaml\" />\n    <Reference Include=\"System\" />\n  </ItemGroup>\n" +
            "  <ItemGroup>\n    <Compile Include=\"Orders.cs\" />\n    <Page Include=\"Main.xaml\" />\n    <Page Include=\"Theme.xaml\" />\n    <Page Include=\"Colors.xaml\" />\n    <Page Include=\"Other.xaml\" />\n    <ApplicationDefinition Include=\"App.xaml\" />\n  </ItemGroup>\n</Project>\n";

        const string Space = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";

        const string Code = "using System;\nusing System.Collections.Generic;\nnamespace App\n{\n" +
            "    public class Order { public int Quantity { get; set; } public string Customer { get; set; } public string Note; }\n" +
            "    public class Orders\n    {\n        public List<Order> All { get; } = new List<Order>();\n        public Order Selected { get; set; }\n        public object Anything { get; set; }\n        public DateTime? Due { get; set; }\n" +
            "        public string Search { get; set; }\n        internal string Hidden { get; set; }\n        public static int Shared { get; set; }\n" +
            "        [Observable] string _title;\n        [Relay] void Save() { }\n        void Delete() { }\n        public string Column() => \"FromText\";\n    }\n" +
            "    public class MoneyConverter { }\n    class ObservableAttribute : Attribute { }\n    class RelayAttribute : Attribute { }\n}\n";

        static TempRepo Repo()
        {
            var repo = new TempRepo();
            repo.Write("App/App.csproj", Project);
            repo.Write("App/Orders.cs", Code);
            repo.Write("App/App.xaml", $"<Application {Space}>\n<Application.Resources><ResourceDictionary><ResourceDictionary.MergedDictionaries><ResourceDictionary Source=\"/App;component/Theme.xaml\" /></ResourceDictionary.MergedDictionaries></ResourceDictionary></Application.Resources>\n</Application>\n");
            repo.Write("App/Theme.xaml", $"<ResourceDictionary {Space}>\n<Style x:Key=\"TitleText\" TargetType=\"TextBlock\" />\n</ResourceDictionary>\n");
            repo.Write("App/Colors.xaml", $"<ResourceDictionary {Space}>\n<SolidColorBrush x:Key=\"PanelBrush\" />\n</ResourceDictionary>\n");
            repo.Write("App/Other.xaml", $"<Window {Space}>\n<Window.Resources><SolidColorBrush x:Key=\"OtherBrush\" /></Window.Resources>\n</Window>\n");
            return repo;
        }

        static string Window(string content, string attributes = "") => $"<Window {Space}{attributes}>\n{content}\n</Window>\n";

        static async Task<string?> CheckAsync(TempRepo repo, string text, string? before = null)
        {
            repo.Write("App/Main.xaml", text);
            return await new SemanticEditCheck(new SemanticWorkspace()).XamlNamesAsync(repo.Root, repo.Context().Walker, repo.Path_("App/Main.xaml"), before, CancellationToken.None);
        }

        [Theory]
        [InlineData("{Binding Label, ElementName=Root}", null)]
        [InlineData("{Binding Labell, ElementName=Root}", "{Binding Labell, ElementName=...}: Panel, the class of that element, has no public property Labell, so this shows nothing. Similar: Label.")]
        [InlineData("{Binding ElementName=Root, Path=Order.Quantiti}", "{Binding Order.Quantiti}: Order is of type Order, which has no public property Quantiti")]
        [InlineData("{Binding Order.Quantity, ElementName=Root}", null)]
        [InlineData("{Binding ActualWidth, ElementName=Root}", null)] // of a base class
        [InlineData("{Binding Help, ElementName=Root}", null)] // a dependency property without a property
        [InlineData("{Binding Nothing, ElementName=Box}", null)] // the class of another element is not looked up
        public async Task A_binding_to_the_control_itself_is_compared_with_its_class(string binding, string? expected)
        {
            using var repo = Repo();
            repo.Write("App/Orders.cs", Code.Replace("    public class MoneyConverter { }", "    public partial class Panel : System.Windows.Controls.UserControl\n    {\n" +
                "        public static readonly System.Windows.DependencyProperty HelpProperty = null;\n        public string Label { get; set; }\n        public Order Order { get; set; }\n    }\n    public class MoneyConverter { }"));
            var found = await CheckAsync(repo, $"<UserControl {Space} x:Class=\"App.Panel\" x:Name=\"Root\">\n<StackPanel><TextBox x:Name=\"Box\" /><TextBlock Text=\"{binding}\" /></StackPanel>\n</UserControl>\n");
            if (expected is null) Assert.Null(found);
            else Assert.Contains(expected, found);
        }

        [Theory]
        [InlineData("dictionaries[0] = new ResourceDictionary { Source = new Uri(name, UriKind.Relative) };", "no file defines a resource with this key")]
        [InlineData("dictionaries[0] = new ResourceDictionary { Source = new Uri(\"/Library;component/\" + name) };", null)]
        [InlineData("dictionaries[0] = new ResourceDictionary { Source = new Uri(\"/App;component/\" + name) };", "no file defines a resource with this key")]
        [InlineData("var d = new ResourceDictionary(); d[name] = 1; dictionaries.Add(d);", null)]
        public async Task Code_that_changes_the_theme_is_no_reason_to_say_nothing(string code, string? expected)
        {
            using var repo = Repo();
            repo.Write("App/Orders.cs", Code.Replace("    public class MoneyConverter { }", "    public class Themes { void Set(string name) { var dictionaries = Application.Current.Resources.MergedDictionaries; " + code + " } }\n    public class MoneyConverter { }"));
            var found = await CheckAsync(repo, Window("<TextBlock Style=\"{StaticResource TitleTxt}\" />"));
            if (expected is null) Assert.Null(found);
            else Assert.Contains(expected, found);
            Assert.Null(await CheckAsync(repo, Window("<TextBlock Background=\"{StaticResource PanelBrush}\" />"))); // Colors.xaml: the code may be what merges it
        }

        [Theory]
        [InlineData("{Binding Search}", null)]
        [InlineData("{Binding Path=Selected.Quantity, StringFormat='{}{0:N0}, 개'}", null)]
        [InlineData("{Binding Serch, UpdateSourceTrigger=PropertyChanged}", "{Binding Serch}: no class has a public property Serch, so this shows nothing and gives no error. Add it to the class of the DataContext, if you have not yet, or correct the name. Similar: Search.")]
        [InlineData("{Binding Selected.Quantiti}", "{Binding Selected.Quantiti}: Selected is of type Order, which has no public property Quantiti, so this shows nothing. Similar: Quantity.")]
        [InlineData("{Binding Selected.Note}", "Selected is of type Order, which has no public property Note")]
        [InlineData("{Binding Note}", "Note of Order is a field. WPF binds to public properties only")]
        [InlineData("{Binding Hidden}", "Hidden of Orders is a property that is not public.")]
        [InlineData("{Binding Shared}", "Shared of Orders is a static property.")]
        [InlineData("{Binding DeleteCommand}", "no class has a public property DeleteCommand")]
        [InlineData("{Binding Title2, Converter={StaticResource TitleText}}", "no class has a public property Title2")]
        [InlineData("{Binding}", null)]
        [InlineData("{Binding .}", null)]
        [InlineData("{Binding All[0].Nothing}", null)] // what an indexer gives
        [InlineData("{Binding All.Count}", null)]
        [InlineData("{Binding Key}", null)] // of a group or a dictionary
        [InlineData("{Binding Anything.Name}", null)]
        [InlineData("{Binding Due.Value.Year}", null)]
        [InlineData("{Binding Year}", null)] // of DateTime, which the code uses
        [InlineData("{Binding Title}", null)] // a generator writes it
        [InlineData("{Binding SaveCommand}", null)]
        [InlineData("{Binding FromText}", null)] // a name that is looked up
        [InlineData("{Binding (Validation.Errors)[0].Nothing}", null)]
        [InlineData("{Binding Nothing, RelativeSource={RelativeSource Self}}", null)]
        [InlineData("{Binding Nothing, Source={x:Static SystemParameters.Border}}", null)]
        [InlineData("{Binding Text, ElementName=Box}", null)]
        [InlineData("{Binding Text, ElementName=Bix}", "ElementName=Bix: no element of this file has that x:Name, so the binding shows nothing. Similar: Box.")]
        [InlineData("{}{Binding Nothing}", null)]
        [InlineData("{TemplateBinding Nothing}", null)]
        public async Task A_binding_needs_a_public_property(string binding, string? problem)
        {
            using var repo = Repo();
            var found = await CheckAsync(repo, Window($"<StackPanel>\n<TextBox x:Name=\"Box\" Text=\"{binding}\" /></StackPanel>"));
            if (problem is null) Assert.Null(found);
            else Assert.StartsWith("  line 3: ", found);
            if (problem is not null) Assert.Contains(problem, found);
        }

        [Theory]
        [InlineData("DataTable")]
        [InlineData("ExpandoObject")]
        public async Task Data_with_names_from_run_time_can_have_any(string type)
        {
            using var repo = Repo();
            repo.Write("App/Orders.cs", Code + $"// {type}\n");
            Assert.Null(await CheckAsync(repo, Window("<TextBlock Text=\"{Binding Nothing}\" />")));
        }

        // How WPF itself takes these was tried with .NET Framework 4.8.
        [Theory]
        [InlineData("<TextBlock Style=\"{StaticResource TitleText}\" />", null)]
        [InlineData("<TextBlock Style=\"{StaticResource TitelText}\" />", "{StaticResource TitelText}: no file defines a resource with this key, so the program fails when this is loaded. Similar: TitleText.")]
        [InlineData("<TextBlock Style=\"{DynamicResource Nothing}\" />", "{DynamicResource Nothing}: no file defines a resource with this key, so it has no effect.")]
        [InlineData("<TextBlock Background=\"{StaticResource PanelBrush}\" />", "PanelBrush is defined in App/Colors.xaml, which no file merges, so the program fails when this is loaded. Add <ResourceDictionary Source")]
        [InlineData("<TextBlock Background=\"{StaticResource OtherBrush}\" />", "OtherBrush is a resource of App/Other.xaml only")]
        [InlineData("<TextBlock Background=\"{DynamicResource OtherBrush}\" />", null)] // this can be a part of that window
        [InlineData("<TextBlock Text=\"{Binding Search, Converter={StaticResource BooleanToVisibilityConverter}}\" />", "<BooleanToVisibilityConverter x:Key=\"BooleanToVisibilityConverter\" />")]
        [InlineData("<TextBlock Text=\"{Binding Search, Converter={StaticResource MoneyConverter}}\" />", "<local:MoneyConverter x:Key=\"MoneyConverter\" />")]
        [InlineData("<Window.Resources><SolidColorBrush x:Key=\"B\" /></Window.Resources><TextBlock Background=\"{StaticResource B}\" />", null)]
        [InlineData("<Window.Resources><Style x:Key=\"S\"><Setter Property=\"A\" Value=\"{StaticResource B}\" /></Style><SolidColorBrush x:Key=\"B\" /></Window.Resources>", null)] // one dictionary
        [InlineData("<StackPanel><TextBlock Background=\"{StaticResource B}\" /><StackPanel.Resources><SolidColorBrush x:Key=\"B\" /></StackPanel.Resources></StackPanel>", "B is defined after this, at line 2, and a StaticResource finds only what comes before it")]
        [InlineData("<StackPanel><Grid><Grid.Resources><SolidColorBrush x:Key=\"B\" /></Grid.Resources></Grid><TextBlock Background=\"{StaticResource B}\" /></StackPanel>", "in the Resources of an element that is not around this one")]
        [InlineData("<TextBlock Style=\"{StaticResource {x:Type Button}}\" />", null)]
        public async Task A_resource_has_to_be_found(string content, string? problem)
        {
            using var repo = Repo();
            var found = await CheckAsync(repo, Window(content));
            if (problem is null) Assert.Null(found);
            else Assert.Contains(problem, found);
        }

        [Fact]
        public async Task The_window_itself_is_read_before_its_resources()
        {
            using var repo = Repo();
            const string Resources = "<Window.Resources><SolidColorBrush x:Key=\"B\" /></Window.Resources>";
            Assert.Contains("B is defined after this, at line 2", await CheckAsync(repo, Window(Resources, " Background=\"{StaticResource B}\"")));
            Assert.Null(await CheckAsync(repo, Window(Resources, " Background=\"{DynamicResource B}\"")));
        }

        [Fact]
        public async Task Resources_of_a_library_can_have_any_key()
        {
            using var repo = Repo();
            var text = Window("<TextBlock Style=\"{StaticResource Nothing}\" />");
            Assert.NotNull(await CheckAsync(repo, text));
            repo.Write("App/Theme.xaml", $"<ResourceDictionary {Space}><ResourceDictionary.MergedDictionaries><ResourceDictionary Source=\"pack://application:,,,/Library;component/Buttons.xaml\" /></ResourceDictionary.MergedDictionaries></ResourceDictionary>\n");
            Assert.Null(await CheckAsync(repo, text));
            repo.Write("App/Theme.xaml", $"<ResourceDictionary {Space} />\n");
            Assert.NotNull(await CheckAsync(repo, text));
            File.Delete(repo.Path_("App/App.xaml")); // the program that uses these controls is somewhere else
            Assert.Null(await CheckAsync(repo, text));
        }

        [Theory]
        [InlineData("Theme|Colors", "Value=\"{StaticResource PanelBrush}\"", "  line 3: Theme.xaml uses {StaticResource PanelBrush}, which is in Colors.xaml. A StaticResource finds only what is merged before it: here it has no value, and a window that uses it fails. Put the line of Colors.xaml (line 4) before the line of Theme.xaml.")]
        [InlineData("Colors|Theme", "Value=\"{StaticResource PanelBrush}\"", null)]
        [InlineData("Theme|Colors", "Value=\"{DynamicResource PanelBrush}\"", null)] // looked up when it is used
        [InlineData("Theme|Colors", "Value=\"Black\"", null)]
        [InlineData("Theme", "Value=\"{StaticResource PanelBrush}\"", null)] // said of the dictionary itself
        [InlineData("Colors|Theme|Colors", "Value=\"{StaticResource PanelBrush}\"", null)]
        public async Task Dictionaries_are_merged_before_those_that_use_them(string merged, string value, string? problem)
        {
            using var repo = Repo();
            repo.Write("App/Theme.xaml", $"<ResourceDictionary {Space}>\n<Style x:Key=\"TitleText\" TargetType=\"TextBlock\"><Setter Property=\"Foreground\" {value} /></Style>\n</ResourceDictionary>\n");
            repo.Write("App/App.xaml", $"<Application {Space}>\n<Application.Resources><ResourceDictionary><ResourceDictionary.MergedDictionaries>\n" +
                string.Concat(merged.Split('|').Select(m => $"<ResourceDictionary Source=\"/App;component/{m}.xaml\" />\n")) + "</ResourceDictionary.MergedDictionaries></ResourceDictionary></Application.Resources>\n</Application>\n");
            var found = await new SemanticEditCheck(new SemanticWorkspace()).XamlNamesAsync(repo.Root, repo.Context().Walker, repo.Path_("App/App.xaml"), null, CancellationToken.None);
            Assert.Equal(problem, found);
        }

        const string Shows = "<Style.Triggers><DataTrigger Binding=\"{Binding Orders.Count}\" Value=\"0\"><Setter Property=\"Visibility\" Value=\"Visible\" /></DataTrigger></Style.Triggers></Style>";
        const string Hidden = "<TextBlock x:Name=\"Empty\" Visibility=\"Collapsed\" ";
        const string Never = "TextBlock Empty has Visibility=\"Collapsed\" itself, and that wins over the trigger in line 2: it never becomes \"Visible\". Take Visibility out of the TextBlock, and ";
        const string IntoIt = "put <Setter Property=\"Visibility\" Value=\"Collapsed\" /> into the style, before <Style.Triggers>.";

        [Theory]
        [InlineData("<Window.Resources><Style TargetType=\"TextBlock\">" + Shows + "</Window.Resources>\n" + Hidden + "/>", Never + IntoIt)]
        [InlineData("<Window.Resources><Style TargetType=\"{x:Type TextBlock}\">" + Shows + "</Window.Resources>\n<StackPanel><TextBlock />" + Hidden + "/></StackPanel>",
            Never + "give it a style of its own: <TextBlock.Style><Style TargetType=\"TextBlock\"><Setter Property=\"Visibility\" Value=\"Collapsed\" /><Style.Triggers>...</Style.Triggers></Style></TextBlock.Style>. The one here is for 2 elements.")]
        [InlineData("<Window.Resources><Style x:Key=\"Note\" TargetType=\"TextBlock\">" + Shows + "</Window.Resources>\n" + Hidden + "Style=\"{StaticResource Note}\" />", Never + IntoIt)]
        [InlineData(Hidden + "><TextBlock.Style><Style TargetType=\"TextBlock\">" + Shows + "</TextBlock.Style></TextBlock>", Never + IntoIt)]
        [InlineData("<TextBlock x:Name=\"Empty\"><TextBlock.Style><Style TargetType=\"TextBlock\"><Setter Property=\"Visibility\" Value=\"Collapsed\" />" + Shows + "</TextBlock.Style></TextBlock>", null)]
        [InlineData("<Window.Resources><Style x:Key=\"Note\" TargetType=\"TextBlock\">" + Shows + "</Window.Resources>\n" + Hidden + "/>", null)] // has another style
        [InlineData("<Window.Resources><Style TargetType=\"Button\">" + Shows + "</Window.Resources>\n" + Hidden + "/>", null)]
        [InlineData("<Window.Resources><Style TargetType=\"TextBlock\">" + Shows + "</Window.Resources>\n<TextBlock Margin=\"4\" />", null)] // another property
        public async Task A_value_of_the_element_wins_over_a_trigger(string content, string? problem)
        {
            using var repo = Repo();
            var found = await CheckAsync(repo, $"<Window {Space}>\n{content}\n</Window>\n");
            if (problem is null) Assert.DoesNotContain("that wins over", found ?? "");
            else Assert.EndsWith(problem, found);
        }

        [Fact]
        public async Task Only_what_the_edit_brought_is_said()
        {
            using var repo = Repo();
            var before = Window("<TextBlock Text=\"{Binding Old}\" />");
            Assert.Null(await CheckAsync(repo, Window("<StackPanel>\n<TextBlock Text=\"{Binding Old}\" />\n</StackPanel>"), before));
            var found = await CheckAsync(repo, Window("<StackPanel>\n<TextBlock Text=\"{Binding Old}\" Tag=\"{Binding New}\" />\n</StackPanel>"), before);
            Assert.Contains("{Binding New}", found);
            Assert.DoesNotContain("{Binding Old}", found);
        }

        [Fact]
        public async Task The_edit_says_so_and_the_review_again()
        {
            using var repo = Repo();
            repo.Write("App/Main.xaml", Window("<TextBlock Text=\"{Binding Search}\" />"));
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "App/Main.xaml" })
                .ThenCall("edit", new { path = "App/Main.xaml", old_string = "{Binding Search}", new_string = "{Binding SearchText}" })
                .ThenAnswer("Done.").ThenAnswer("OK").ThenAnswer("OK");
            var check = new SemanticEditCheck(new SemanticWorkspace());
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool(check)), context, new SystemPromptBuilder(repo.Root, config, "")) { CheckXaml = (files, token) => check.XamlAfterAsync(context, files, token) };

            await agent.RunAsync("Change the binding", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("WARNING: the build does not check these names, but they do not work when the program runs:\n  line 2: {Binding SearchText}: no class has", llm.Requests[2].Messages.Last().Content);
            Assert.Contains("App/Main.xaml\n  line 2: {Binding SearchText}: no class has", llm.Requests[3].Messages.Last().Content);
            Assert.Equal(1, context.Stats[AgentStats.EditXamlNames]);
            Assert.Equal(1, context.Stats[AgentStats.ReviewXamlNames]);
        }

        [Fact]
        public async Task A_property_that_goes_away_leaves_its_bindings_behind()
        {
            using var repo = Repo();
            repo.Write("App/Main.xaml", Window("<TextBlock Text=\"{Binding Search}\" Tag=\"{Binding Old}\" />"));
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            context.Backups.Save(repo.Path_("App/Orders.cs"));
            repo.Write("App/Orders.cs", Code.Replace("string Search ", "string SearchText "));
            var found = await new SemanticEditCheck(new SemanticWorkspace()).XamlAfterAsync(context, ChangedFile.In(context.Backups), CancellationToken.None);
            Assert.Contains("App/Main.xaml\n  line 2: {Binding Search}: no class has a public property Search", found);
            Assert.Contains("Similar: SearchText.", found);
            Assert.DoesNotContain("Old", found);
        }
    }
}
