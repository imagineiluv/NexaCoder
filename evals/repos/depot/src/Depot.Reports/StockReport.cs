using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Depot.Core;
using Depot.Data;
using Depot.Stock;

namespace Depot.Reports
{
    public sealed record StockRow(string ProductId, string Name, int OnHand, int Reserved, decimal Value, bool Low);

    public sealed class StockReport
    {
        readonly StockLedger _ledger;
        readonly ProductRepository _products;

        public StockReport(StockLedger ledger, ProductRepository products)
        {
            _ledger = ledger;
            _products = products;
        }

        public IReadOnlyList<StockRow> Rows() =>
            _products.All()
                .Select(p => new StockRow(p.Id, p.Name, _ledger.OnHand(p.Id), _ledger.Reserved(p.Id), _ledger.OnHand(p.Id) * p.Price, _ledger.OnHand(p.Id) < p.ReorderPoint))
                .OrderBy(r => r.ProductId, StringComparer.Ordinal)
                .ToList();

        public string Text()
        {
            var text = new StringBuilder("Stock\n");
            foreach (var row in Rows()) text.Append($"{row.ProductId,-10} {row.Name,-24} {row.OnHand,6} {row.Reserved,6} {row.Value,14:N0}{(row.Low ? "  LOW" : "")}\n");
            return text.ToString();
        }
    }
}
