using System;
using Xunit;

namespace Shop.Tests
{
    public class HiddenTryRemoveTests
    {
        [Fact]
        public void An_order_without_enough_stock_is_not_paid()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 2);
            var order = new Order(new Customer("Kim"));
            order.Lines.Add(new OrderLine("Pen", 1000m, 3));
            Assert.Throws<InvalidOperationException>(() => new OrderService(inventory, new CustomerService()).Pay(order));
            Assert.Equal((OrderStatus.Open, 0m, 2), (order.Status, order.Customer.TotalSpent, inventory.StockOf("Pen")));
        }

        [Fact]
        public void An_order_with_enough_stock_is_paid()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 3);
            var order = new Order(new Customer("Kim"));
            order.Lines.Add(new OrderLine("Pen", 1000m, 3));
            new OrderService(inventory, new CustomerService()).Pay(order);
            Assert.Equal((OrderStatus.Paid, 3000m, 0), (order.Status, order.Customer.TotalSpent, inventory.StockOf("Pen")));
        }
    }
}
