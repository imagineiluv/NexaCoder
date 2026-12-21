using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    /// <summary>Charges an invoice as soon as it is issued.</summary>
    public sealed class PaymentProcessor
    {
        readonly CustomerRepository _customers;
        readonly OrderRepository _orders;
        readonly InvoiceRepository _invoices;
        readonly GatewaySelector _gateways;
        readonly IClock _clock;
        readonly EventBus _bus;

        public PaymentProcessor(CustomerRepository customers, OrderRepository orders, InvoiceRepository invoices, GatewaySelector gateways, IClock clock, EventBus bus)
        {
            _customers = customers;
            _orders = orders;
            _invoices = invoices;
            _gateways = gateways;
            _clock = clock;
            _bus = bus;
        }

        public void OnInvoiceIssued(InvoiceIssued issued)
        {
            var order = _orders.Get(issued.OrderId);
            var invoice = _invoices.Get(issued.InvoiceId);
            var customer = _customers.Get(order.CustomerId);
            var result = _gateways.For(order.Method).Charge(customer, invoice);
            if (!result.Accepted)
            {
                _bus.Publish(new PaymentDeclined(order.Id, invoice.Id, result.Reason));
                return;
            }

            // On credit the invoice stays open until the customer settles it.
            invoice.Paid = order.Method != PaymentMethod.Credit;
            invoice.PaidThrough = result.Reference;
            _invoices.Save(invoice);
            order.Status = OrderStatus.Paid;
            order.PaidAt = _clock.Now;
            _orders.Save(order);
            _customers.Save(customer);
            _bus.Publish(new PaymentCaptured(order.Id, invoice.Id, invoice.Total));
        }
    }
}
