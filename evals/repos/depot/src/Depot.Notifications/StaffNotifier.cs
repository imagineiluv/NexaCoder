using Depot.Core;
using Depot.Data;

namespace Depot.Notifications
{
    /// <summary>Tells the staff about what needs a person.</summary>
    public sealed class StaffNotifier
    {
        const string Purchasing = "purchasing@depot.example";
        const string Accounts = "accounts@depot.example";

        readonly ProductRepository _products;
        readonly Settings _settings;
        readonly Outbox _outbox;

        public StaffNotifier(ProductRepository products, Settings settings, Outbox outbox)
        {
            _products = products;
            _settings = settings;
            _outbox = outbox;
        }

        public void OnPurchaseRequested(PurchaseRequested request)
        {
            if (!_settings.Flag("notify.lowStock")) return;
            var product = _products.Get(request.ProductId);
            _outbox.Add(Purchasing, $"Order {request.Quantity} x {product.Name}", $"Supplier: {request.SupplierId}, product: {product.Id}");
        }

        public void OnCreditRefused(CreditRefused refused) =>
            _outbox.Add(Accounts, $"Credit refused for {refused.CustomerId}", $"Order {refused.OrderId}, limit {refused.Limit:N0} won.");
    }
}
