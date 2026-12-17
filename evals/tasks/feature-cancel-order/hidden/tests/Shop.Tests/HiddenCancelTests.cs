using System;
using Xunit;

namespace Shop.Tests
{
    public class HiddenCancelTests
    {
        readonly Inventory _inventory = new Inventory();
        readonly OrderService _service;
        readonly Order _order = new Order(new Customer("Lee"));

        public HiddenCancelTests()
        {
            _service = new OrderService(_inventory, new CustomerService());
            _inventory.Add("Pen", 10);
            _order.Lines.Add(new OrderLine("Pen", 1000m, 3));
        }

        [Fact]
        public void Cancelling_a_paid_order_puts_the_items_back()
        {
            _service.Pay(_order);
            _service.Cancel(_order);

            Assert.Equal(10, _inventory.StockOf("Pen"));
            Assert.Equal(OrderStatus.Cancelled, _order.Status);
        }

        [Fact]
        public void Cancelling_an_open_order_leaves_the_stock()
        {
            _service.Cancel(_order);

            Assert.Equal(10, _inventory.StockOf("Pen"));
            Assert.Equal(OrderStatus.Cancelled, _order.Status);
        }

        [Fact]
        public void A_cancelled_order_cannot_be_cancelled_again()
        {
            _service.Cancel(_order);

            Assert.Throws<InvalidOperationException>(() => _service.Cancel(_order));
        }
    }
}
