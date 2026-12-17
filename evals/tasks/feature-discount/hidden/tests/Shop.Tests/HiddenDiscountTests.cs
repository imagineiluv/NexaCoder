using Xunit;

namespace Shop.Tests
{
    public class HiddenDiscountTests
    {
        static decimal Total(decimal price, int quantity)
        {
            var order = new Order(new Customer("Lee"));
            order.Lines.Add(new OrderLine("Item", price, quantity));
            return new OrderService(new Inventory(), new CustomerService()).Total(order);
        }

        [Fact]
        public void Ten_percent_off_above_100000() => Assert.Equal(180000m, Total(200000m, 1));

        [Fact]
        public void Ten_percent_off_at_exactly_100000() => Assert.Equal(90000m, Total(50000m, 2));

        [Fact]
        public void No_discount_below_100000() => Assert.Equal(99999m, Total(99999m, 1));
    }
}
