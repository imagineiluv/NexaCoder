using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Raise() in a constructor says that ".ctor" changed.</summary>
    public class RaisedNameTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Base =
            "using System.ComponentModel;\nusing System.Runtime.CompilerServices;\n\nnamespace Desk\n{\n    public abstract class Observable : INotifyPropertyChanged\n    {\n" +
            "        public event PropertyChangedEventHandler PropertyChanged;\n" +
            "        protected void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));\n" +
            "        protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = null) { field = value; Raise(name); return true; }\n    }\n\n" +
            "    public class Log { public void Write(string text, [CallerMemberName] string from = null) { } }\n    public class Row : Observable { int _n; public int Total { get => _n; set => Set(ref _n, value); } public int Other { get; } }\n}\n";

        static string File(string inConstructor, string members = "") =>
            "namespace Desk\n{\n    public class Orders : Observable\n    {\n        readonly Row _row = new Row();\n        readonly Log _log = new Log();\n        int _count;\n        public Orders()\n        {\n" +
            "            " + inConstructor + "\n        }\n\n        public int Total => _row.Total;\n        public int Count { get => _count; set => Set(ref _count, value); }\n" + members + "    }\n}\n";

        static TempRepo Repo()
        {
            var repo = new TempRepo();
            repo.Write("Desk/Desk.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Desk/Observable.cs", Base);
            return repo;
        }

        static async Task<string?> In(string file, string? before = null)
        {
            using var repo = Repo();
            repo.Write("Desk/Orders.cs", file);
            if (before is not null) repo.Write("before.txt", before);
            var files = new[] { new ChangedFile(repo.Path_("Desk/Orders.cs"), before is null ? null : repo.Path_("before.txt"), new[] { 1 }) };
            return await Check.RaisedNamesAsync(repo.Context(), files, CancellationToken.None);
        }

        const string Follows = "_row.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(Row.Total)) { Raise(); } };";

        [Theory]
        [InlineData(Follows, "Desk/Orders.cs, line 10: Raise() in the constructor of Orders says that \".ctor\" changed, and nothing on the screen is updated: " +
            "without a name it takes the member it is written in. Give it the property that changed: Raise(nameof(Total)).")]
        [InlineData("_row.PropertyChanged += (s, e) => { if (e.PropertyName == \"Total\") Raise(); };", "Raise(nameof(Total)).")]
        [InlineData("_row.PropertyChanged += (s, e) => Raise();", "Raise(nameof(TheProperty)).")]
        [InlineData("_row.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(Row.Other)) Raise(); };", "Raise(nameof(TheProperty)).")] // Orders has no such property
        public async Task In_a_constructor_it_is_named(string code, string expected) => Assert.EndsWith(expected, await In(File(code)));

        [Theory]
        [InlineData("void Load() { Set(ref _count, 3); }", "Set(ref _count, 3) in Load says that \"Load\" changed")]
        [InlineData("void Load() => Raise();", "Raise() in Load says that \"Load\" changed")]
        public async Task In_a_method_as_well(string member, string expected) => Assert.Contains(expected, await In(File("", member)));

        [Theory]
        [InlineData("_row.PropertyChanged += (s, e) => Raise(nameof(Total));")]
        [InlineData("_row.PropertyChanged += (s, e) => Raise(name: nameof(Total));")]
        [InlineData("_row.PropertyChanged += (s, e) => Raise(null);")] // all of them
        [InlineData("_log.Write(\"made\");")] // the caller is what a log wants
        public async Task What_says_the_right_thing_is_not(string code) => Assert.Null(await In(File(code)));

        [Fact]
        public async Task Nor_what_was_so_before() => Assert.Null(await In(File(Follows + " // new"), File(Follows)));

        [Fact]
        public async Task The_edit_says_so_at_once()
        {
            using var repo = Repo();
            repo.Write("Desk/Orders.cs", File("_count = 1;"));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Desk/Orders.cs" });
            var result = await new EditTool(Check).Run(context, new { path = "Desk/Orders.cs", old_string = "_count = 1;", new_string = "_count = 1;\n            " + Follows });
            Assert.Contains("\nWARNING: line 11: Raise() in the constructor of Orders says that \".ctor\" changed", result.Output);
            Assert.Equal(1, context.Stats["edit.raisedName"]);
        }
    }
}
