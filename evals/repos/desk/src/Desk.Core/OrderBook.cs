using System.Collections.Generic;

namespace Desk.Core
{
    /// <summary>The orders that both windows show.</summary>
    public sealed class OrderBook
    {
        readonly List<Order> _orders = new();

        public IReadOnlyList<Order> Orders => _orders;

        public void Add(Order order) => _orders.Add(order);

        /// <summary>Takes an order out; false when there is none with this id.</summary>
        public bool Remove(string id) => _orders.RemoveAll(o => o.Id == id) > 0;

        public static OrderBook Sample()
        {
            var book = new OrderBook();
            book.Add(new Order("A-001", "Hanbit", 2, 12000m));
            book.Add(new Order("A-002", "Mirae", 1, 45000m));
            book.Add(new Order("A-003", "Hangang", 5, 3000m));
            return book;
        }
    }
}
