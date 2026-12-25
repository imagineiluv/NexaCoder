using System;
using System.Collections.Generic;

namespace Shop
{
    /// <summary>Stock per product. Product names ignore case.</summary>
    public sealed class Inventory
    {
        readonly Dictionary<string, int> _stock = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly object _gate = new object();

        /// <summary>Number of products that have ever been stocked.</summary>
        public int Count
        {
            get { lock (_gate) return _stock.Count; }
        }

        public int StockOf(string product)
        {
            lock (_gate) return _stock.TryGetValue(product, out var stock) ? stock : 0;
        }

        public void Add(string product, int quantity)
        {
            if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
            lock (_gate) _stock[product] = StockOf(product) + quantity;
        }

        /// <summary>Takes a quantity out of stock. Throws when there is not enough in stock.</summary>
        public void Remove(string product, int quantity)
        {
            if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
            lock (_gate)
            {
                int stock = StockOf(product);
                if (stock < quantity) throw new InvalidOperationException($"Only {stock} of {product} in stock.");
                _stock[product] = stock - quantity;
            }
        }
    }
}
