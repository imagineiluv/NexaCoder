using System.Linq;
using NexaCoder.Core.Agent;
using Xunit;

namespace NexaCoder.Tests
{
    public class BoundariesTests
    {
        [Theory]
        [InlineData("capacity가 1보다 작으면 ArgumentOutOfRangeException을 던집니다.", "if (capacity < 0) throw new ArgumentOutOfRangeException();", "\"capacity가 1보다 작\", but your change has `capacity < 0`, which treats 0 the other way. Compare with 1")]
        [InlineData("Throw if `capacity` is less than 1.", "if (_capacity < 0) throw new Exception();", "\"`capacity` is less than 1\", but your change has `_capacity < 0`, which treats 0 the other way. Compare with 1")]
        [InlineData("The capacity must be at least 1", "if (0 > this.capacity) throw new Exception();", "\"capacity must be at least 1\", but your change has `0 > this.capacity`, which treats 0 the other way.")]
        [InlineData("retries는 5 이하", "if (retries > 3) return;", "\"retries는 5 이하\", but your change has `retries > 3`, which treats 4 the other way. Compare with 5")]
        public void Another_number_for_the_same_name_is_found(string request, string code, string expected) =>
            Assert.Contains(expected, Boundaries.Wrong(request, "@@ -1 +1,2 @@\n+" + code + "\n"));

        [Theory]
        [InlineData("if (capacity < 1) throw new Exception();")]
        [InlineData("if (capacity <= 0) throw new Exception();")] // the same for whole numbers
        [InlineData("if (capacity < 1) throw new Exception();\n+if (capacity > 0) Run();")]
        [InlineData("if (capacity < Smallest) throw new Exception();\n+if (capacity > 100) Warn();")] // Smallest may be 1
        [InlineData("const int Smallest = 1;\n+if (capacity < Smallest) throw new Exception();")]
        [InlineData("if (count < 0) throw new Exception();")] // another name
        [InlineData("_capacity = capacity;")]
        public void The_number_for_the_name_is_right_or_not_known(string code) =>
            Assert.Null(Boundaries.Wrong("capacity가 1보다 작으면 예외를 던집니다.", "@@ -1 +1,2 @@\n+" + code + "\n"));

        [Fact]
        public void Two_numbers_for_one_name_are_left_alone() =>
            Assert.Null(Boundaries.Wrong("level이 1보다 작으면 A, level이 9보다 크면 B", "@@ -1 +1,2 @@\n+if (level < 0) A();\n"));

        [Theory]
        // The number goes with the higher values.
        [InlineData("합계가 100,000원 이상이면 10% 할인", "if (total > 100000m)", "total > 100000")]
        [InlineData("합계가 10만원 이상이면 할인", "return total <= 100_000 ? total : total * 0.9m;", "total <= 100_000")]
        [InlineData("재고가 5개 미만이면 표시", "if (stock <= 5) Show();", "stock <= 5")]
        [InlineData("Orders of at least 50 are free", "bool free = 50 < order.Total();", "50 < order.Total")]
        [InlineData("Show items with less than 5 left", "items.Where(i => i.Count <= 5)", "i.Count <= 5")]
        [InlineData("10% off for 20 or more", "if (count > 20)", "count > 20")]
        // It goes with the lower values.
        [InlineData("3회 초과하면 잠금", "if (tries >= 3) Lock();", "tries >= 3")]
        [InlineData("길이는 20자 이하", "if (name.Length >= 20) throw new ArgumentException();", "name.Length >= 20")]
        [InlineData("lock after more than 3 tries", "if (tries >= 3)", "tries >= 3")]
        [InlineData("no more than 10 lines", "if (lines.Count() >= 10) return;", "lines.Count() >= 10")]
        [InlineData("재고가 5개보다 적으면 표시", "if (stock <= 5) Show();", "stock <= 5")]
        [InlineData("길이가 20보다 길면 자르기", "if (name.Length >= 20) Cut();", "name.Length >= 20")]
        // Through a constant.
        [InlineData("100,000원 이상 할인", "const decimal Limit = 100000m;\n+if (total > Limit)", "total > Limit")]
        public void A_number_on_the_wrong_side_is_found(string request, string code, string comparison)
        {
            var note = Boundaries.Wrong(request, "--- a/A.cs\n+++ b/A.cs\n@@ -1 +1,2 @@\n x\n+" + code + "\n");
            Assert.NotNull(note);
            Assert.Contains("`" + comparison, note);
        }

        [Theory]
        [InlineData("합계가 100,000원 이상이면 10% 할인", "if (total >= 100000m)")]
        [InlineData("합계가 100,000원 이상이면 10% 할인", "if (total < 100000m) return total;")]
        [InlineData("합계가 100,000원 이상이면 10% 할인", "if (100000m <= total)")]
        [InlineData("3회 초과하면 잠금", "if (tries > 3) Lock();")]
        [InlineData("no more than 10 lines", "if (count > 10) throw new InvalidOperationException();")]
        [InlineData("no less than 10 lines", "if (count < 10) throw new InvalidOperationException();")]
        [InlineData("재고가 5개보다 적으면 표시", "if (stock < 5) Show();")]
        [InlineData("재고가 5개보다 적지 않으면 표시", "if (stock <= 5) Show();")] // not read
        // Another number, no number, or a line that was there before.
        [InlineData("100,000원 이상", "if (total > 0)")]
        [InlineData("이상 없는지 확인", "if (total > 0)")]
        [InlineData("100,000원 이상", "Run();\n if (total > 100000m)")]
        // Not a comparison.
        [InlineData("5개 이상", "Func<int> five = () => 5; // more than > 5")]
        [InlineData("5개 이상", "var x = y >> 5;")]
        // Two rules with one number: not clear which comparison belongs to which.
        [InlineData("5개 이상이면 A, 5개 이하이면 B", "if (n > 5) A();")]
        [InlineData("5개 이상이면 A", "if (n >= 5) A();\n+if (m > 5) B();")]
        public void Nothing_is_said_when_it_is_right_or_not_clear(string request, string code) =>
            Assert.Null(Boundaries.Wrong(request, "--- a/A.cs\n+++ b/A.cs\n@@ -1 +1,2 @@\n x\n+" + code + "\n"));
    }
}
