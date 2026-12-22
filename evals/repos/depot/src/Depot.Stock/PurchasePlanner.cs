using System.Collections.Generic;
using Depot.Core;
using Depot.Data;

namespace Depot.Stock
{
    /// <summary>Orders more from the supplier: enough to reach the reorder point times stock.reorderCover.</summary>
    public sealed class PurchasePlanner
    {
        readonly ProductRepository _products;
        readonly Settings _settings;
        readonly EventBus _bus;
        readonly List<PurchaseRequested> _requests = new();

        public PurchasePlanner(ProductRepository products, Settings settings, EventBus bus)
        {
            _products = products;
            _settings = settings;
            _bus = bus;
        }

        public IReadOnlyList<PurchaseRequested> Requests => _requests;

        public void OnStockBelowReorderPoint(StockBelowReorderPoint low)
        {
            var product = _products.Get(low.ProductId);
            if (!product.Active || product.SupplierId.Length == 0) return;
            int target = low.ReorderPoint * _settings.Whole("stock.reorderCover");
            var request = new PurchaseRequested(product.Id, target - low.OnHand, product.SupplierId);
            _requests.Add(request);
            _bus.Publish(request);
        }
    }
}
