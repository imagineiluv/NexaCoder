using Xunit;

namespace Shop.Tests
{
    public class HiddenOrderTotalTests
    {
        [Fact]
        public void The_order_knows_its_total()
        {
            var order = new Order(new Customer("Kim"));
            Assert.Equal(0m, order.Total);
            order.Lines.Add(new OrderLine("Pen", 1000m, 3));
            order.Lines.Add(new OrderLine("Note", 2500m, 2));
            Assert.Equal(8000m, order.Total);
            Assert.False(typeof(Order).GetProperty("Total").CanWrite);
        }
    }
}
