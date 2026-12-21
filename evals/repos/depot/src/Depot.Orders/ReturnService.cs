using System.Linq;
using Depot.Core;
using Depot.Data;
using Depot.Stock;

namespace Depot.Orders
{
    public sealed record ReturnReceipt(string OrderId, string ProductId, int Quantity, decimal Refund);

    /// <summary>Goods that come back after shipping, within returns.days of the payment.</summary>
    public sealed class ReturnService
    {
        readonly OrderRepository _orders;
        readonly StockLedger _ledger;
        readonly Settings _settings;
        readonly IClock _clock;

        public ReturnService(OrderRepository orders, StockLedger ledger, Settings settings, IClock clock)
        {
            _orders = orders;
            _ledger = ledger;
            _settings = settings;
            _clock = clock;
        }

        /// <param name="damaged">Damaged goods are refunded in full but not put back on the shelf.</param>
        public ReturnReceipt Accept(string orderId, string productId, int quantity, bool damaged)
        {
            var order = _orders.Get(orderId);
            if (order.Status != OrderStatus.Shipped || order.PaidAt is not { } paidAt) throw new DomainException("RETURN_STATE", $"Order {order.Id} is {order.Status}; only shipped orders can be returned.");
            if ((_clock.Now.Date - paidAt.Date).TotalDays > _settings.Whole("returns.days")) throw new DomainException("RETURN_LATE", "The time for returns is over.");
            var line = order.Lines.FirstOrDefault(l => l.ProductId == productId) ?? throw new DomainException("RETURN_LINE", $"{productId} is not on order {order.Id}.");
            if (quantity <= 0 || quantity > line.Quantity) throw new DomainException("QUANTITY", $"Between 1 and {line.Quantity} can be returned.");

            decimal amount = line.UnitPrice * quantity;
            if (!damaged)
            {
                _ledger.Receive(productId, quantity, "return " + order.Id);
                amount -= Rounding.Price(amount * _settings.Number("returns.restockFeePercent") / 100m);
            }

            return new ReturnReceipt(order.Id, productId, quantity, amount);
        }
    }
}
