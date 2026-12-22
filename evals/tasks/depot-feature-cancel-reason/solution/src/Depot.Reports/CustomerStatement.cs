using System.Linq;
using System.Text;
using Depot.Core;
using Depot.Data;

namespace Depot.Reports
{
    /// <summary>What a customer owes, invoice by invoice.</summary>
    public sealed class CustomerStatement
    {
        readonly CustomerRepository _customers;
        readonly InvoiceRepository _invoices;
        readonly OrderRepository _orders;

        public CustomerStatement(CustomerRepository customers, InvoiceRepository invoices, OrderRepository orders)
        {
            _customers = customers;
            _invoices = invoices;
            _orders = orders;
        }

        public string Text(string customerId)
        {
            var customer = _customers.Get(customerId);
            var text = new StringBuilder($"Statement for {customer.Name} ({customer.Id})\n");
            foreach (var invoice in _invoices.Unpaid(customer.Id).Where(i => i.Active).OrderBy(i => i.DueDate))
            {
                text.Append($"{invoice.Id}  due {invoice.DueDate:yyyy-MM-dd} {invoice.Total,14:N0}\n");
            }

            foreach (var order in _orders.Of(customer.Id).Where(o => o.Status == OrderStatus.Cancelled)) text.Append($"Cancelled {order.Id}: {order.CancelReason}\n");
            text.Append($"Outstanding {customer.Outstanding:N0}, points {customer.Points}\n");
            return text.ToString();
        }
    }
}
