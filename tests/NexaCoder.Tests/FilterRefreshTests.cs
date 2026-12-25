using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"The filter is applied automatically when SearchText changes": it is not.</summary>
    public class FilterRefreshTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Auto = "public string SearchText { get; set; } = \"\";";
        const string Written = "string _text = \"\";\n        public string SearchText { get => _text; set { _text = value; } }";
        const string Start = "Orders.cs, line 14: the filter asks for SearchText, and nothing calls Refresh(). A view asks its filter once for each item, and not again when SearchText changes, so the list stays as it is. " +
            "Keep the view in a field and call Refresh() on it when SearchText is set";
        const string AutoEnd = ": { get; set; } does nothing then, so give SearchText a field and a setter that sets it, tells the change like the other properties here, and calls Refresh().";

        static string File(string inConstructor, string members) =>
            "using System.Collections.ObjectModel;\nusing System.ComponentModel;\nusing System.Windows.Data;\n\nnamespace Desk\n{\n    public class Orders\n    {\n        public ObservableCollection<string> Names { get; } = new ObservableCollection<string>();\n" +
            "        readonly string _fixed = \"a\";\n        class Search { public string Filter { get; set; } }\n        public Orders()\n        {\n            " + inConstructor + "\n        }\n        " + members + "\n    }\n}\n";

        static async Task<string?> In(string inConstructor, string members, string? before = null, string? other = null)
        {
            using var repo = new TempRepo();
            repo.Write("Desk.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup><ItemGroup>" +
                "<Reference Include=\"PresentationFramework\" /><Reference Include=\"PresentationCore\" /><Reference Include=\"WindowsBase\" /></ItemGroup></Project>");
            repo.Write("Orders.cs", File(inConstructor, members));
            if (other is not null) repo.Write("Window.cs", other);
            if (before is not null) repo.Write("before.txt", before);
            var files = new[] { new ChangedFile(repo.Path_("Orders.cs"), before is null ? null : repo.Path_("before.txt"), new[] { 1 }) };
            return await Check.FilterRefreshAsync(repo.Context(), files, CancellationToken.None);
        }

        const string Lambda = "CollectionViewSource.GetDefaultView(Names).Filter = o => ((string)o).Contains(SearchText);";
        const string Matches = "\n        bool Matches(object o) => ((string)o).Contains(_text);";

        [Fact]
        public async Task A_filter_that_is_asked_once_is_named() => Assert.Equal(Start + AutoEnd, await In(Lambda, Auto));

        [Theory]
        [InlineData(Lambda, Written)]
        [InlineData("CollectionViewSource.GetDefaultView(Names).Filter = Matches;", Written + Matches)]
        [InlineData("var view = new ListCollectionView(Names) { Filter = Matches };", Written + Matches)]
        public async Task With_a_setter_only_the_call_is_missing(string set, string members) => Assert.Equal(Start + ".", await In(set, members));

        [Theory]
        [InlineData(Lambda, "string _text = \"\";\n        public string SearchText { get => _text; set { _text = value; CollectionViewSource.GetDefaultView(Names).Refresh(); } }")]
        [InlineData("CollectionViewSource.GetDefaultView(Names).Filter = o => ((string)o).Contains(_fixed);", Auto)] // never changes
        [InlineData("CollectionViewSource.GetDefaultView(Names).Filter = null;", Auto)]
        [InlineData("new Search().Filter = SearchText;", Auto)] // another Filter
        public async Task What_is_asked_again_or_never_changes_is_not(string set, string members) => Assert.Null(await In(set, members));

        [Fact]
        public async Task Nor_when_another_file_does_it() => Assert.Null(await In(Lambda, Auto, other: "namespace Desk { class Window { System.ComponentModel.ICollectionView _v; void Changed() { _v.Refresh(); } } }"));

        [Fact]
        public async Task Nor_what_was_so_before() => Assert.Null(await In(Lambda, Auto, before: File(Lambda, "")));
    }
}
