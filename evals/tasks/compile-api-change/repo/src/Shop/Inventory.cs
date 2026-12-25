using System;
using System.Collections.Generic;

namespace Shop
{
    /// <summary>Stock per product. Product names ignore case.</summary>
    public sealed class Inventory
    {
        readonly Dictionary<string, int> _stock = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Number of products that have ever been stocked.</summary>
        public int Count => _stock.Count;

        public int StockOf(string product) => _stock.TryGetValue(product, out var stock) ? stock : 0;

        public void Add(string product, int quantity)
        {
            if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
            _stock[product] = StockOf(product) + quantity;
        }

        /// <summary>Takes a quantity out of stock. False, and nothing changes, when there is not enough in stock.</summary>
        public bool TryRemove(string product, int quantity)
        {
            if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
            int stock = StockOf(product);
            if (stock < quantity) return false;
            _stock[product] = stock - quantity;
            return true;
        }
    }
}
