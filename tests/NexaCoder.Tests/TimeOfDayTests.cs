using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Dates that keep their time though the request says that it does not count.</summary>
    public class TimeOfDayTests
    {
        const string Asked = "영업일을 계산해 주세요.\n- start의 시각은 무시하고, 결과의 시각은 0시입니다.";
        const string Search = "var current = start; while (days > 0) { current = current.AddDays(1); if (IsOpen(current.Date)) days--; } ";

        static string? Kept(string request, string body, string? before = null, string path = "src/Days.cs")
        {
            using var repo = new TempRepo();
            string File(string code) => "class Days\n{\n    public static DateTime Next(DateTime start, int days, DateTime? until)\n    {\n        " + code + "\n    }\n}\n";
            repo.Write(path, File(body));
            if (before is not null) repo.Write("before.txt", File(before));
            return TimeOfDay.Kept(request, new[] { new ChangedFile(repo.Path_(path), before is null ? null : repo.Path_("before.txt"), new[] { 1 }) }, repo.Context().Display);
        }

        [Theory]
        [InlineData(Search + "return current;", "current")]
        [InlineData("return start;", "start")]
        [InlineData("if (days == 0) return start.AddDays(1); start = start.AddDays(2); return start;", "start.AddDays(1)")]
        [InlineData("return days == 0 ? start.Date : start.AddDays(days);", "days == 0 ? start.Date : start.AddDays(days)")]
        [InlineData(Search + "return current.Date;", null)]
        [InlineData("start = start.Date; " + Search + "return current;", null)]
        [InlineData("var current = start.Date; return current.AddDays(1);", null)]
        [InlineData("return new DateTime(start.Year, start.Month, 1);", null)]
        [InlineData("return Next(start, 1, null);", null)] // not known
        public void A_date_with_the_time_of_a_parameter_is_named(string body, string? returned)
        {
            var text = Kept(Asked, body);
            if (returned is null) Assert.Null(text);
            else Assert.Equal($"src/Days.cs, line 5: the request says that the time of day does not count, and Next gives {returned} back with the time that start came with. Take it off at the beginning: start = start.Date;", text);
        }

        [Theory]
        [InlineData("The time of day is ignored.", true)]
        [InlineData("Ignore the time of start.", true)]
        [InlineData("시간은 상관없이 날짜로만 비교합니다.", true)]
        [InlineData("시작 시각부터 days일 뒤의 시각을 돌려줍니다.", false)]
        [InlineData("Add the next business day.", false)]
        public void Only_when_the_request_says_so(string request, bool told) => Assert.Equal(told, Kept(request, "return start;") is not null);

        [Fact]
        public void Only_in_what_was_changed()
        {
            Assert.Null(Kept(Asked, "return start;", before: "return start;"));
            Assert.NotNull(Kept(Asked, "return start;", before: "return until.Value;"));
            Assert.Null(Kept(Asked, "return start;", path: "tests/DaysTests.cs"));
        }
    }
}
