using System;
using Xunit;

namespace Shop.Tests
{
    public class HiddenPartialPayTests
    {
        static (Inventory, OrderService, Order) Case(params (string Product, int Quantity)[] lines)
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 10);
            inventory.Add("Note", 5);
            var order = new Order(new Customer("Kim"));
            foreach (var (product, quantity) in lines) order.Lines.Add(new OrderLine(product, 100m, quantity));
            return (inventory, new OrderService(inventory, new CustomerService()), order);
        }

        [Fact]
        public void A_failed_payment_changes_nothing()
        {
            var (inventory, service, order) = Case(("Pen", 3), ("Note", 6));
            Assert.Throws<InvalidOperationException>(() => service.Pay(order));
            Assert.Equal(10, inventory.StockOf("Pen"));
            Assert.Equal(5, inventory.StockOf("Note"));
            Assert.Equal(OrderStatus.Open, order.Status);
            Assert.Equal(0m, order.Customer.TotalSpent);
        }

        [Fact]
        public void Lines_of_the_same_product_count_together()
        {
            var (inventory, service, order) = Case(("Note", 1), ("Pen", 6), ("pen", 5));
            Assert.Throws<InvalidOperationException>(() => service.Pay(order));
            Assert.Equal(10, inventory.StockOf("Pen"));
            Assert.Equal(5, inventory.StockOf("Note"));
        }

        [Fact]
        public void An_order_that_takes_everything_is_paid()
        {
            var (inventory, service, order) = Case(("Pen", 4), ("PEN", 6), ("Note", 5));
            service.Pay(order);
            Assert.Equal(0, inventory.StockOf("Pen"));
            Assert.Equal(0, inventory.StockOf("Note"));
            Assert.Equal(1500m, order.Customer.TotalSpent);
        }
    }
}
