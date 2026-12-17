using Xunit;

namespace Shop.Tests
{
    public class HiddenRenameTests
    {
        [Fact]
        public void CalculateTotal_adds_the_lines()
        {
            var order = new Order(new Customer("Lee"));
            order.Lines.Add(new OrderLine("Cup", 4500m, 2));

            Assert.Equal(9000m, new OrderService(new Inventory(), new CustomerService()).CalculateTotal(order));
        }
    }
}
