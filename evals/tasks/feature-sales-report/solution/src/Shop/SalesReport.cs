using System;
using System.Collections.Generic;
using System.Linq;

namespace Shop
{
    /// <summary>What was sold of one product.</summary>
    public sealed class ProductSales
    {
        public ProductSales(string product, int quantity, decimal amount)
        {
            Product = product;
            Quantity = quantity;
            Amount = amount;
        }

        public string Product { get; }

        public int Quantity { get; }

        public decimal Amount { get; }
    }

    public static class SalesReport
    {
        /// <summary>Sales of the paid orders, the largest amount first.</summary>
        public static IReadOnlyList<ProductSales> ByProduct(IEnumerable<Order> orders) => orders
            .Where(o => o.Status == OrderStatus.Paid)
            .SelectMany(o => o.Lines)
            .GroupBy(l => l.Product, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProductSales(g.First().Product, g.Sum(l => l.Quantity), g.Sum(l => l.Price * l.Quantity)))
            .OrderByDescending(p => p.Amount).ThenBy(p => p.Product, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
