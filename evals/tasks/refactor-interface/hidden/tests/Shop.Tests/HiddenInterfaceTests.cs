using System.Collections.Generic;
using Xunit;

namespace Shop.Tests
{
    public class HiddenInterfaceTests
    {
        sealed class Fake : IInventory
        {
            public readonly List<string> Calls = new List<string>();

            public int Count => 1;

            public int StockOf(string product) => 100;

            public void Add(string product, int quantity) => Calls.Add($"add {product} {quantity}");

            public void Remove(string product, int quantity) => Calls.Add($"remove {product} {quantity}");
        }

        [Fact]
        public void The_service_works_with_any_inventory()
        {
            var fake = new Fake();
            var order = new Order(new Customer("Kim"));
            order.Lines.Add(new OrderLine("Pen", 1000m, 3));
            new OrderService(fake, new CustomerService()).Pay(order);
            Assert.Equal(new[] { "remove Pen 3" }, fake.Calls);
            IInventory real = new Inventory();
            real.Add("Pen", 2);
            Assert.Equal((1, 2), (real.Count, real.StockOf("pen")));
        }
    }
}
