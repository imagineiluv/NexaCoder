using System;
using Xunit;

namespace Shop.Tests
{
    public class OrderServiceTests
    {
        static OrderService NewService(Inventory inventory) => new OrderService(inventory, new CustomerService());

        static Inventory Stocked(string product, int quantity)
        {
            var inventory = new Inventory();
            inventory.Add(product, quantity);
            return inventory;
        }

        [Fact]
        public void Total_adds_price_times_quantity()
        {
            var order = new Order(new Customer("Kim"));
            order.Lines.Add(new OrderLine("Pen", 1000m, 3));
            order.Lines.Add(new OrderLine("Note", 2500m, 2));

            Assert.Equal(8000m, NewService(new Inventory()).Total(order));
        }

        [Fact]
        public void Pay_takes_the_lines_out_of_stock()
        {
            var inventory = Stocked("Pen", 10);
            var order = new Order(new Customer("Kim"));
            order.Lines.Add(new OrderLine("Pen", 1000m, 3));

            NewService(inventory).Pay(order);

            Assert.Equal(7, inventory.StockOf("Pen"));
            Assert.Equal(OrderStatus.Paid, order.Status);
        }

        [Fact]
        public void Pay_records_the_purchase_for_the_customer()
        {
            var customer = new Customer("Kim");
            var order = new Order(customer);
            order.Lines.Add(new OrderLine("Pen", 1000m, 2));

            NewService(Stocked("Pen", 10)).Pay(order);

            Assert.Equal(2000m, customer.TotalSpent);
        }

        [Fact]
        public void A_paid_order_cannot_be_paid_again()
        {
            var order = new Order(new Customer("Kim"));
            order.Lines.Add(new OrderLine("Pen", 1000m, 1));
            var service = NewService(Stocked("Pen", 10));
            service.Pay(order);

            Assert.Throws<InvalidOperationException>(() => service.Pay(order));
        }

        [Fact]
        public void A_cancelled_order_cannot_be_paid()
        {
            var order = new Order(new Customer("Kim")) { Status = OrderStatus.Cancelled };
            order.Lines.Add(new OrderLine("Pen", 1000m, 1));

            Assert.Throws<InvalidOperationException>(() => NewService(Stocked("Pen", 10)).Pay(order));
        }

        [Fact]
        public void A_payment_that_fails_for_missing_stock_changes_neither_customer_nor_order()
        {
            var customer = new Customer("Kim");
            var order = new Order(customer);
            order.Lines.Add(new OrderLine("Pen", 1000m, 11));

            Assert.Throws<InvalidOperationException>(() => NewService(Stocked("Pen", 10)).Pay(order));
            Assert.Equal(0m, customer.TotalSpent);
            Assert.Equal(OrderStatus.Open, order.Status);
        }
    }
}
