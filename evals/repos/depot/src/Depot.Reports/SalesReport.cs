using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Depot.Core;
using Depot.Data;

namespace Depot.Reports
{
    public sealed record SalesRow(string ProductId, string Name, int Quantity, decimal Amount);

    /// <summary>What was sold in a period, by product. An order counts on the day it was paid.</summary>
    public sealed class SalesReport
    {
        readonly OrderRepository _orders;
        readonly ProductRepository _products;

        public SalesReport(OrderRepository orders, ProductRepository products)
        {
            _orders = orders;
            _products = products;
        }

        /// <param name="to">The last day, included.</param>
        public IReadOnlyList<SalesRow> Rows(DateTime from, DateTime to) =>
            _orders.All()
                .Where(o => o.Status is OrderStatus.Paid or OrderStatus.Shipped && o.PaidAt >= from.Date && o.PaidAt < to.Date.AddDays(1))
                .SelectMany(o => o.Lines)
                .GroupBy(l => l.ProductId)
                .Select(g => new SalesRow(g.Key, _products.Get(g.Key).Name, g.Sum(l => l.Quantity), g.Sum(l => l.Amount)))
                .OrderByDescending(r => r.Amount)
                .ThenBy(r => r.ProductId, StringComparer.Ordinal)
                .ToList();

        public string Text(DateTime from, DateTime to)
        {
            var rows = Rows(from, to);
            var text = new StringBuilder($"Sales {from:yyyy-MM-dd} to {to:yyyy-MM-dd}\n");
            foreach (var row in rows) text.Append($"{row.ProductId,-10} {row.Name,-24} {row.Quantity,6} {row.Amount,14:N0}\n");
            text.Append($"{"Total",-35} {rows.Sum(r => r.Quantity),6} {rows.Sum(r => r.Amount),14:N0}\n");
            return text.ToString();
        }

        public string Csv(DateTime from, DateTime to)
        {
            var text = new StringBuilder("product,name,quantity,amount\n");
            foreach (var row in Rows(from, to))
            {
                text.Append(Data.Csv.Line(new[] { row.ProductId, row.Name, Data.Csv.Text(row.Quantity), Data.Csv.Text(row.Amount) })).Append('\n');
            }

            return text.ToString();
        }
    }
}
