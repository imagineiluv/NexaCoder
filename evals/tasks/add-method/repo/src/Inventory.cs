using System.Collections.Generic;

namespace Warehouse;

/// <summary>Items in stock, by SKU.</summary>
public sealed class Inventory
{
    private readonly Dictionary<string, int> _stock = new();

    /// <summary>Number of distinct SKUs in stock.</summary>
    public int Count => _stock.Count;

    /// <summary>Adds stock for a SKU.</summary>
    public void Add(string sku, int quantity)
    {
        _stock[sku] = _stock.TryGetValue(sku, out var current) ? current + quantity : quantity;
    }

    /// <summary>Returns the quantity in stock for a SKU, or 0.</summary>
    public int QuantityOf(string sku) => _stock.TryGetValue(sku, out var q) ? q : 0;
}
