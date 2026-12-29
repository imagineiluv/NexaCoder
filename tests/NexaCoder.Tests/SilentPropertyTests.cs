using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A binding to a property that is right and of which the window never hears.</summary>
    public class SilentPropertyTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Base =
            "using System.ComponentModel;\nusing System.Runtime.CompilerServices;\n\nnamespace Desk\n{\n    public abstract class Observable : INotifyPropertyChanged\n    {\n" +
            "        public event PropertyChangedEventHandler PropertyChanged;\n" +
            "        protected void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));\n" +
            "        protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = null) { field = value; Raise(name); return true; }\n    }\n\n" +
            "    public class Order { public int Quantity { get; set; } public string Id { get; } }\n" +
            "    public class Line : Observable { int _n; public int Amount { get => _n; set => Set(ref _n, value); } }\n}\n";

        static string Row(string members) =>
            "using System.Collections.Generic;\nusing System.Collections.ObjectModel;\nusing System.Linq;\n\nnamespace Desk\n{\n    public class Row : Observable\n    {\n        readonly Order _order = new Order();\n" +
            "        int _quantity;\n" + string.Concat(members.Split('\n').Select(m => "        " + m + "\n")) + "    }\n}\n";

        static string Window(string bindings) => "<Window x:Class=\"Desk.Main\" xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\n    <StackPanel>\n" +
            string.Concat(bindings.Split(' ').Select(b => $"        <TextBlock Text=\"{{Binding {b}}}\" />\n")) + "    </StackPanel>\n</Window>\n";

        /// <param name="xamlBefore">The window before the request; null when the request did not change it.</param>
        static async Task<string?> In(string members, string bound = "IsChanged", string? before = null, string? xamlBefore = null)
        {
            using var repo = new TempRepo();
            repo.Write("Desk/Desk.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Desk/Observable.cs", Base);
            repo.Write("Desk/Row.cs", Row(members));
            repo.Write("Desk/Main.xaml", Window(bound));
            repo.Write("Desk/Main.xaml.cs", "namespace Desk { public partial class Main { } }");
            var files = new List<ChangedFile>();
            if (before is not null)
            {
                repo.Write("row.txt", Row(before));
                files.Add(new ChangedFile(repo.Path_("Desk/Row.cs"), repo.Path_("row.txt"), new[] { 1 }));
            }

            if (xamlBefore is not null)
            {
                repo.Write("main.txt", Window(xamlBefore));
                files.Add(new ChangedFile(repo.Path_("Desk/Main.xaml"), repo.Path_("main.txt"), new[] { 1 }));
            }

            return await Check.SilentPropertiesAsync(repo.Context(), files, CancellationToken.None);
        }

        const string Quantity = "public int Quantity { get => _quantity; set { _quantity = value; Raise(); } }\n";
        const string Changed = "public bool IsChanged => _quantity != _order.Quantity;\n";
        const string Save = "public void Save() => _order.Quantity = _quantity;\n";

        [Fact]
        public async Task What_changes_it_is_named() => Assert.Equal(
            "Desk/Row.cs, line 12: a window shows IsChanged, and Quantity (line 11), Save (line 13) change what it reads without telling the window, which keeps showing the old value. " +
            "Add Raise(nameof(IsChanged)); there, after the change.", await In(Quantity + Changed + Save, before: Quantity + Save));

        [Fact]
        public async Task A_property_that_was_there_is_named_when_a_window_shows_it_for_the_first_time()
        {
            Assert.Contains("a window shows IsChanged, and Quantity (line 11) changes what it reads", await In(Quantity + Changed, "IsChanged Quantity", xamlBefore: "Quantity"));
            Assert.Null(await In(Quantity + Changed, "IsChanged Quantity", xamlBefore: "IsChanged")); // it was shown before
            Assert.Null(await In(Quantity + Changed, "Quantity", before: Quantity)); // nothing shows it
        }

        [Theory]
        [InlineData("public int Quantity { get => _quantity; set => Set(ref _quantity, value); }")]
        [InlineData("public void Quantity() { _quantity++; }")]
        [InlineData("public void Quantity(string text) { int.TryParse(text, out _quantity); }")]
        [InlineData("public void Quantity() { _quantity += 2; Raise(nameof(Other)); }\npublic int Other => 1;")]
        public async Task Any_change_counts(string member) => Assert.Contains("Quantity (line 12) changes what it reads", await In(Changed + member, before: member));

        [Theory]
        [InlineData("public int Quantity { get => _quantity; set { _quantity = value; Raise(); Raise(nameof(IsChanged)); } }")]
        [InlineData("public int Quantity { get => _quantity; set { _quantity = value; Raise(null); } }")] // all of them
        [InlineData("public int Quantity { get => _quantity; set { _quantity = value; Raise(string.Empty); } }")]
        [InlineData("public int Quantity { get => _quantity; set { _quantity = value; Tell(); } }\nvoid Tell() => Raise(\"IsChanged\");")]
        [InlineData("void Put(int value) => _quantity = value;\npublic void Up() { Put(1); Raise(nameof(IsChanged)); }")] // whoever calls it tells
        [InlineData("public Row() { _quantity = 3; }")] // no window yet
        [InlineData("public Row() { PropertyChanged += (s, e) => { if (e.PropertyName == \"Quantity\") Raise(nameof(IsChanged)); }; }\npublic int Quantity { get => _quantity; set { _quantity = value; Raise(); } }")]
        [InlineData("public void Copy(Order other) { other = new Order { Quantity = 3 }; }")]
        public async Task What_tells_the_window_is_not(string member) => Assert.Null(await In(Changed + member, before: member));

        [Fact]
        public async Task A_setter_answers_for_those_who_use_it()
        {
            const string twice = "public int Twice => Quantity * 2;\n", reset = "public void Reset() => Quantity = 0;\n";
            Assert.Contains("and Quantity (line 11) changes what it reads", await In(Quantity + twice + reset, "Twice", before: Quantity + reset));
            Assert.Null(await In("public int Quantity { get => _quantity; set { _quantity = value; Raise(nameof(Twice)); } }\n" + twice + reset, "Twice", before: reset));
        }

        const string Lines = "public ObservableCollection<Line> Lines { get; } = new ObservableCollection<Line>();\n";

        [Fact]
        public async Task A_list_has_to_be_listened_to()
        {
            const string start = "Desk/Row.cs, line 12: a window shows IsEmpty, and nothing tells the window when it changes: it keeps showing the first value. " +
                "It reads Lines: write in the constructor Lines.CollectionChanged += (sender, e) => Raise(nameof(IsEmpty));";
            Assert.Equal(start, await In(Lines + "public bool IsEmpty => Lines.Count == 0;\npublic void Add() => Lines.Add(new Line());", "IsEmpty", before: Lines));
            Assert.Null(await In(Lines + "public bool IsEmpty => Lines.Count == 0;\npublic Row() { Lines.CollectionChanged += (s, e) => Raise(nameof(IsEmpty)); }\npublic void Add() => Lines.Add(new Line());", "IsEmpty", before: Lines));
        }

        [Fact]
        public async Task And_what_is_in_it() => Assert.EndsWith(
            "Raise(nameof(Sum)); It reads values of each Line too: do the same with PropertyChanged of each Line in Lines, also of one that is added later.", await In(Lines + "public int Sum => Lines.Sum(l => l.Amount);", "Sum", before: Lines));

        [Theory]
        [InlineData("readonly List<Line> _lines = new List<Line>();\npublic int Count => _lines.Count;\npublic void Add() => _lines.Add(new Line());", "Add (line 13) changes what it reads")]
        [InlineData("readonly List<Line> _lines = new List<Line>();\npublic int Count => _lines.Count;", null)] // nothing changes it
        [InlineData("public int Count => 3;", null)]
        [InlineData("public string Count => _order.Id;", null)]
        [InlineData("public int Count { get { return _order.Quantity; } }", null)] // of the model, and nothing here sets it
        public async Task A_plain_list_when_something_is_put_in(string members, string? expected)
        {
            var found = await In(members, "Count", before: "");
            if (expected is null) Assert.Null(found);
            else Assert.Contains(expected, found);
        }

        [Fact]
        public async Task A_class_that_does_not_tell_at_all_is_left_alone()
        {
            using var repo = new TempRepo();
            repo.Write("Desk.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>");
            repo.Write("Main.xaml", Window("Twice"));
            const string rest = "int _n; public int N { get => _n; set => _n = value; } public int Twice => _n * 2; }";
            foreach (var type in new[] { "class Plain { ", "class Woven : System.ComponentModel.INotifyPropertyChanged { public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged; " }) // Fody writes the rest
            {
                repo.Write("Plain.cs", type + rest);
                Assert.Null(await Check.SilentPropertiesAsync(repo.Context(), new[] { new ChangedFile(repo.Path_("Plain.cs"), null, new[] { 1 }) }, CancellationToken.None));
            }
        }

        [Theory]
        [InlineData("{Binding IsLate}", "IsLate")]
        [InlineData("{Binding Path=Selected.IsLate, Mode=OneWay}", "IsLate")]
        [InlineData("{Binding Total, StringFormat={}{0:N0}}", "Total")]
        [InlineData("{Binding Total, Converter={StaticResource Money}, FallbackValue=x}", "Total")]
        [InlineData("{Binding Mode=OneWay, Path=Total}", "Total")]
        [InlineData("{Binding}", "")]
        [InlineData("{Binding ElementName=List}", "")]
        public void Bindings_are_read(string binding, string expected)
        {
            Assert.Equal(expected, string.Join(",", SilentProperty.Bound($"<TextBlock Text=\"{binding}\" />")));
            Assert.Equal(new[] { "Total" }, SilentProperty.Bound("<MultiBinding><Binding Path=\"Total\" Mode=\"OneWay\" /></MultiBinding>"));
        }
    }
}
