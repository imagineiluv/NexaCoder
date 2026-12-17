using Xunit;

namespace Shop.Tests
{
    public class HiddenLowStockTests
    {
        static Inventory Stock()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 2);
            inventory.Add("apple", 10);
            inventory.Add("Cable", 5);
            inventory.Add("desk", 1);
            return inventory;
        }

        [Fact]
        public void Products_at_or_below_the_threshold_by_name() =>
            Assert.Equal(new[] { "Cable", "desk", "Pen" }, Stock().LowStock(5));

        [Fact]
        public void Nothing_when_every_product_has_more() => Assert.Empty(Stock().LowStock(0));
    }
}
