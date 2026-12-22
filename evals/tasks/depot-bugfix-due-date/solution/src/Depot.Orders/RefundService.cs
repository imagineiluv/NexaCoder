using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    /// <summary>Takes back the invoice of a cancelled order.</summary>
    public sealed class RefundService
    {
        readonly CustomerRepository _customers;
        readonly InvoiceRepository _invoices;

        public RefundService(CustomerRepository customers, InvoiceRepository invoices)
        {
            _customers = customers;
            _invoices = invoices;
        }

        /// <summary>What was paid back to customers so far.</summary>
        public decimal Refunded { get; private set; }

        public void OnOrderCancelled(OrderCancelled cancelled)
        {
            if (_invoices.ForOrder(cancelled.OrderId) is not { Active: true } invoice) return;
            invoice.Active = false;
            _invoices.Save(invoice);
            if (invoice.Paid)
            {
                Refunded += invoice.Total;
                return;
            }

            if (!invoice.PaidThrough.StartsWith("CREDIT-", System.StringComparison.Ordinal)) return;
            var customer = _customers.Get(invoice.CustomerId);
            customer.Outstanding -= invoice.Total;
            customer.OldestDueDate = _invoices.Unpaid(customer.Id)
                .Where(i => i.Active && i.PaidThrough.StartsWith("CREDIT-", System.StringComparison.Ordinal))
                .Min(i => (System.DateTime?)i.DueDate);
            _customers.Save(customer);
        }
    }
}
