using Depot.Core;
using Depot.Data;

namespace Depot.Notifications
{
    /// <summary>Tells the customer what happens to an order.</summary>
    public sealed class CustomerNotifier
    {
        readonly CustomerRepository _customers;
        readonly OrderRepository _orders;
        readonly Outbox _outbox;

        public CustomerNotifier(CustomerRepository customers, OrderRepository orders, Outbox outbox)
        {
            _customers = customers;
            _orders = orders;
            _outbox = outbox;
        }

        public void OnPaymentCaptured(PaymentCaptured captured) => Tell(captured.OrderId, "Payment received", $"We received {captured.Amount:N0} won.");

        public void OnPaymentDeclined(PaymentDeclined declined) => Tell(declined.OrderId, "Payment failed", $"The payment was declined: {declined.Reason}.");

        public void OnStockShortage(StockShortage shortage) => Tell(shortage.OrderId, "Delivery delayed", $"{shortage.ProductId} is out of stock. Your order goes on as soon as it arrives.");

        public void OnOrderShipped(OrderShipped shipped) => Tell(shipped.OrderId, "Order shipped", $"Tracking number: {shipped.TrackingNumber}");

        public void OnOrderCancelled(OrderCancelled cancelled) => Tell(cancelled.OrderId, "Order cancelled", $"Reason: {cancelled.Reason}");

        void Tell(string orderId, string subject, string body)
        {
            var customer = _customers.Get(_orders.Get(orderId).CustomerId);
            _outbox.Add(customer.Email, $"[{orderId}] {subject}", body);
        }
    }
}
