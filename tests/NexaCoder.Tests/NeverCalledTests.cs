using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>GetError has the right condition and the right text, and nothing calls it.</summary>
    public class NeverCalledTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        static string Row(string members, string bases = "") =>
            "using System;\n\nnamespace Desk\n{\n    public class Row" + bases + "\n    {\n        int _n;\n        public bool IsChanged() => _n > 0;\n" + members + "\n    }\n}\n";

        const string GetError = "        public string GetError() => _n < 1 ? \"too small\" : null;";

        static async Task<string?> In(string file, string? before = null, string request = "수량이 1보다 작으면 저장할 수 없게 하고, 창에 알려 주세요.", string? xaml = null)
        {
            using var repo = new TempRepo();
            repo.Write("Desk/Desk.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Desk/Row.cs", file);
            repo.Write("Desk/Window.xaml", xaml ?? "<Window />");
            repo.Write("before.txt", before ?? Row(""));
            var files = new[] { new ChangedFile(repo.Path_("Desk/Row.cs"), before == "" ? null : repo.Path_("before.txt"), new[] { 1 }) };
            return await Check.NeverCalledAsync(repo.Context(), request, files, CancellationToken.None);
        }

        [Fact]
        public async Task It_is_named() => Assert.Equal(
            "Desk/Row.cs, GetError (line 9) is new, and nothing calls it: the program does what it did before. If the request needs it, call it from the code that has to change; else take it out again.", await In(Row(GetError)));

        [Fact]
        public async Task Two_of_them_together() =>
            Assert.Contains("GetError (line 9) and Check (line 10) are new, and nothing calls them", await In(Row(GetError + "\n        void Check() { }")));

        [Theory]
        [InlineData(GetError + "\n        public bool CanSave => GetError() == null;")]
        [InlineData("        public override string ToString() => \"row\";")]
        [InlineData("        [Obsolete] public void Old() { }")] // something may look for the attribute
        [InlineData("        public string GetErrors { get; set; }")] // no method
        public async Task What_is_used_or_called_by_others_is_not(string members) => Assert.Null(await In(Row(members)));

        [Fact]
        public async Task Nor_what_an_interface_of_the_framework_wants() => Assert.Null(await In(Row("        public int CompareTo(Row other) => 0;", " : IComparable<Row>"), Row("", " : IComparable<Row>")));

        [Fact]
        public async Task Nor_what_the_window_speaks_of() => Assert.Null(await In(Row("        void OnRowClick(object sender, EventArgs e) { }"), xaml: "<Window><Button Click=\"OnRowClick\" /></Window>"));

        [Fact]
        public async Task Nor_what_the_request_asks_for_by_name() => Assert.Null(await In(Row(GetError), request: "Row.GetError()를 추가해 주세요."));

        [Fact]
        public async Task Nor_what_was_there_before() => Assert.Null(await In(Row(GetError + " // new"), Row(GetError)));

        [Fact]
        public async Task Nor_a_new_file() => Assert.Null(await In(Row(GetError), ""));
    }
}
