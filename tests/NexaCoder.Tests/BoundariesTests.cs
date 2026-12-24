using System.Linq;
using NexaCoder.Core.Agent;
using Xunit;

namespace NexaCoder.Tests
{
    public class BoundariesTests
    {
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
