using System;
using Xunit;

namespace Shop.Tests
{
    public class HiddenStockTests
    {
        [Fact]
        public void Removing_more_than_the_stock_throws_and_keeps_the_stock()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 2);

            Assert.Throws<InvalidOperationException>(() => inventory.Remove("Pen", 3));
            Assert.Equal(2, inventory.StockOf("Pen"));
        }

        [Fact]
        public void Removing_an_unknown_product_throws()
        {
            var inventory = new Inventory();

            Assert.Throws<InvalidOperationException>(() => inventory.Remove("Desk", 1));
            Assert.Equal(0, inventory.StockOf("Desk"));
        }

        [Fact]
        public void Removing_exactly_the_stock_leaves_zero()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 2);
            inventory.Remove("Pen", 2);

            Assert.Equal(0, inventory.StockOf("Pen"));
        }

        [Fact]
        public void Paying_for_more_than_the_stock_fails_and_changes_nothing()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 1);
            var order = new Order(new Customer("Lee"));
            order.Lines.Add(new OrderLine("Pen", 1000m, 2));

            Assert.Throws<InvalidOperationException>(() => new OrderService(inventory, new CustomerService()).Pay(order));
            Assert.Equal(1, inventory.StockOf("Pen"));
            Assert.Equal(OrderStatus.Open, order.Status);
        }
    }
}
