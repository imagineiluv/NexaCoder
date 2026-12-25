using System;
using System.Globalization;
using Xunit;

namespace Shop.Tests
{
    public class HiddenBusinessDaysTests
    {
        static readonly DateTime[] Holidays = { new DateTime(2026, 9, 24, 13, 0, 0), new DateTime(2026, 9, 25), new DateTime(2026, 9, 26), new DateTime(2026, 9, 24) };

        // 2026-09-21 is a Monday; Thursday 24 to Saturday 26 are holidays.
        [Theory]
        [InlineData("2026-09-14", 1, "2026-09-15")]
        [InlineData("2026-09-14", 5, "2026-09-21")]
        [InlineData("2026-09-18", 1, "2026-09-21")]
        [InlineData("2026-09-19", 1, "2026-09-21")]
        [InlineData("2026-09-23", 1, "2026-09-28")]
        [InlineData("2026-09-14", 0, "2026-09-14")]
        [InlineData("2026-09-24", 0, "2026-09-28")]
        [InlineData("2026-09-28", -1, "2026-09-23")]
        [InlineData("2026-09-20", -1, "2026-09-18")]
        [InlineData("2026-09-21", -6, "2026-09-11")]
        public void Counts_business_days(string start, int days, string expected) =>
            Assert.Equal(Day(expected), BusinessDays.Add(Day(start), days, Holidays));

        [Fact]
        public void The_time_of_day_does_not_count() =>
            Assert.Equal(Day("2026-09-28"), BusinessDays.Add(Day("2026-09-23").AddHours(17.5), 1, Holidays));

        static DateTime Day(string text) => DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
