using Xunit;

namespace Shop.Tests
{
    public class HiddenTotalTests
    {
        static decimal Total(params OrderLine[] lines)
        {
            var order = new Order(new Customer("Lee"));
            order.Lines.AddRange(lines);
            return new OrderService(new Inventory(), new CustomerService()).Total(order);
        }

        [Fact]
        public void An_empty_order_costs_nothing() => Assert.Equal(0m, Total());

        [Fact]
        public void One_line_counts() => Assert.Equal(9000m, Total(new OrderLine("Cup", 4500m, 2)));

        [Fact]
        public void Every_line_counts() =>
            Assert.Equal(16500m, Total(new OrderLine("Cup", 4500m, 2), new OrderLine("Pen", 1000m, 3), new OrderLine("Bag", 4500m, 1)));
    }
}
