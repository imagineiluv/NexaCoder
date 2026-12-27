using System.Linq;
using Desk.Core;
using Xunit;

namespace Desk.Tests
{
    public class OrderBookTests
    {
        [Fact]
        public void Removes_an_order_by_its_id()
        {
            var book = OrderBook.Sample();
            Assert.True(book.Remove("A-002"));
            Assert.False(book.Remove("A-002"));
            Assert.Equal(new[] { "A-001", "A-003" }, book.Orders.Select(o => o.Id));
        }
    }
}
