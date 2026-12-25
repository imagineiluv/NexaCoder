using System;
using System.Threading.Tasks;

namespace Desk.Core
{
    /// <summary>Reads new orders from the server into the book.</summary>
    public sealed class OrderFeed
    {
        readonly OrderBook _book;
        readonly Func<Order[]> _read;

        public OrderFeed(OrderBook book, Func<Order[]> read)
        {
            _book = book;
            _read = read;
        }

        /// <summary>The new orders are in the book. The argument is their number.</summary>
        public event EventHandler<int>? Loaded;

        /// <summary>Starts to read; the server may take a while.</summary>
        public Task LoadAsync() => Task.Run(() =>
        {
            var orders = _read();
            foreach (var order in orders) _book.Add(order);
            Loaded?.Invoke(this, orders.Length);
        });
    }
}
