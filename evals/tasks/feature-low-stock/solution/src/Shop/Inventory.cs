using System;
using System.Collections.Generic;
using System.Linq;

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

        /// <summary>Takes a quantity out of stock. Throws when there is not enough in stock.</summary>
        public void Remove(string product, int quantity)
        {
            if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
            int stock = StockOf(product);
            if (stock < quantity) throw new InvalidOperationException($"Only {stock} of {product} in stock.");
            _stock[product] = stock - quantity;
        }

        /// <summary>Products with at most <paramref name="threshold"/> in stock, by name (case ignored).</summary>
        public IReadOnlyList<string> LowStock(int threshold) =>
            _stock.Where(p => p.Value <= threshold).Select(p => p.Key).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
