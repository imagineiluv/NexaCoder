using System.Collections.Generic;
using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    /// <summary>Points for what was paid for goods, without shipping and tax. A cancelled order loses its points again.</summary>
    public sealed class LoyaltyPoints
    {
        readonly CustomerRepository _customers;
        readonly OrderRepository _orders;
        readonly InvoiceRepository _invoices;
        readonly Settings _settings;
        readonly Dictionary<string, int> _earned = new();

        public LoyaltyPoints(CustomerRepository customers, OrderRepository orders, InvoiceRepository invoices, Settings settings)
        {
            _customers = customers;
            _orders = orders;
            _invoices = invoices;
            _settings = settings;
        }

        public void OnPaymentCaptured(PaymentCaptured captured)
        {
            var invoice = _invoices.Get(captured.InvoiceId);
            var customer = _customers.Get(invoice.CustomerId);
            decimal percent = _settings.Number(customer.Grade == CustomerGrade.Gold ? "points.percent.gold" : "points.percent.default");
            int points = Rounding.Points((invoice.Goods - invoice.Discount) * percent / 100m);
            customer.Points += points;
            _earned[captured.OrderId] = points;
            _customers.Save(customer);
        }

        public void OnOrderCancelled(OrderCancelled cancelled)
        {
            if (!_earned.TryGetValue(cancelled.OrderId, out var points)) return;
            var customer = _customers.Get(_orders.Get(cancelled.OrderId).CustomerId);
            customer.Points -= points;
            _earned.Remove(cancelled.OrderId);
            _customers.Save(customer);
        }
    }
}
