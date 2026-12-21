using System;
using System.Collections.Generic;
using Depot.Core;
using Depot.Data;

namespace Depot.Stock
{
    /// <summary>Notices when a product falls below its reorder point. It speaks up once, until the stock has recovered.</summary>
    public sealed class ReorderWatcher
    {
        readonly ProductRepository _products;
        readonly EventBus _bus;
        readonly HashSet<string> _below = new(StringComparer.OrdinalIgnoreCase);

        public ReorderWatcher(ProductRepository products, EventBus bus)
        {
            _products = products;
            _bus = bus;
        }

        public void OnStockLevelChanged(StockLevelChanged changed)
        {
            if (_products.Find(changed.ProductId) is not { } product) return;
            if (changed.OnHand >= product.ReorderPoint)
            {
                _below.Remove(product.Id);
                return;
            }

            if (_below.Add(product.Id)) _bus.Publish(new StockBelowReorderPoint(product.Id, changed.OnHand, product.ReorderPoint));
        }
    }
}
