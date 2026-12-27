using System.IO;
using NexaCoder.Core.Agent;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"대소문자 무시" in the request, and Contains in the new code.</summary>
    public class AskedCaseTests
    {
        const string Asked = "고객 이름에 그 글자가 들어 있는 주문만 보이고(대소문자 무시), 비우면 모두 보입니다.";
        const string Plain = "class Search { bool Is(string a, string b) => a.Contains(b); }";

        static string? In(string request, string code, string path = "src/Search.cs", string? before = null)
        {
            using var repo = new TempRepo();
            repo.Write(path, code + "\n");
            if (before is not null) repo.Write("before.txt", before + "\n");
            var files = new[] { new ChangedFile(repo.Path_(path), before is null ? null : repo.Path_("before.txt"), new[] { 1 }) };
            return AskedCase.Missing(request, files, repo.Context().Display);
        }

        [Fact]
        public void It_is_named_with_what_to_write() => Assert.Equal(
            "The request says \"대소문자 무시\", and line 1 of src/Search.cs tells \"a\" from \"A\": Contains(b). Compare with StringComparison.OrdinalIgnoreCase: text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0 for a part " +
            "(Contains takes no comparison in .NET Framework), string.Equals(a, b, StringComparison.OrdinalIgnoreCase) for a whole text.", In(Asked, Plain));

        [Theory]
        [InlineData("대소문자를 구분하지 않고 찾게 해 주세요.", "대소문자를 구분하지 않고")]
        [InlineData("대소문자 구분 없이 찾아 주세요.", "대소문자 구분 없이")]
        [InlineData("대소문자는 상관없습니다.", "대소문자는 상관없습니다")]
        [InlineData("The search is case-insensitive.", "case-insensitive")]
        [InlineData("Find it, ignoring case.", "ignoring case")]
        [InlineData("대소문자를 무시하지 마세요.", null)]
        [InlineData("대소문자를 구분해서 찾아 주세요.", null)]
        [InlineData("In this case, ignore the header.", null)]
        public void What_a_request_says(string request, string? words)
        {
            var found = In(request, Plain);
            if (words is null) Assert.Null(found);
            else Assert.StartsWith($"The request says \"{words}\", and line 1", found);
        }

        [Theory]
        [InlineData("class Search { bool Is(string a, string b) => a.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0; }")]
        [InlineData("class Search { bool Is(string a, string b) => a.ToUpperInvariant().Contains(b); }")]
        [InlineData("class Search { bool Is(string a) => a.IndexOf(',') >= 0; }")] // a character
        [InlineData("class Search { int Is(string a) => a.Length; }")]
        public void Code_that_does_it_or_compares_nothing_is_not(string code) => Assert.Null(In(Asked, code));

        [Fact]
        public void Nor_a_test() => Assert.Null(In(Asked, Plain, "tests/Search.Tests/SearchTests.cs"));

        [Fact]
        public void Nor_a_line_that_was_there_before() => Assert.Null(In(Asked, "class A { }\n" + Plain, before: Plain));
    }
}
