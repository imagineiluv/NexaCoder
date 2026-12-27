using System;
using Xunit;

namespace Shop.Tests
{
    public class InventoryTests
    {
        [Fact]
        public void Add_increases_the_stock_and_ignores_case()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 3);
            inventory.Add("pen", 2);

            Assert.Equal(5, inventory.StockOf("PEN"));
            Assert.Equal(1, inventory.Count);
        }

        [Fact]
        public void Remove_decreases_the_stock()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 3);
            Assert.True(inventory.TryRemove("Pen", 2));

            Assert.Equal(1, inventory.StockOf("Pen"));
        }

        [Fact]
        public void Quantities_must_be_positive()
        {
            var inventory = new Inventory();

            Assert.Throws<ArgumentOutOfRangeException>(() => inventory.Add("Pen", 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => inventory.TryRemove("Pen", -1));
        }
    }
}
