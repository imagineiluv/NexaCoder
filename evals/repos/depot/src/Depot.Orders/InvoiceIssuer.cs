using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    /// <summary>Writes the invoice once the goods are reserved. An order on credit needs room under the customer's limit.</summary>
    public sealed class InvoiceIssuer
    {
        const int DaysToPay = 14;

        readonly CustomerRepository _customers;
        readonly OrderRepository _orders;
        readonly InvoiceRepository _invoices;
        readonly PriceCalculator _prices;
        readonly CreditPolicy _credit;
        readonly IdGenerator _ids;
        readonly IClock _clock;
        readonly EventBus _bus;

        public InvoiceIssuer(CustomerRepository customers, OrderRepository orders, InvoiceRepository invoices, PriceCalculator prices,
            CreditPolicy credit, IdGenerator ids, IClock clock, EventBus bus)
        {
            _customers = customers;
            _orders = orders;
            _invoices = invoices;
            _prices = prices;
            _credit = credit;
            _ids = ids;
            _clock = clock;
            _bus = bus;
        }

        public void OnStockReserved(StockReserved reserved)
        {
            var order = _orders.Get(reserved.OrderId);
            var customer = _customers.Get(order.CustomerId);
            var price = _prices.For(customer, order);
            if (order.Method == PaymentMethod.Credit && !_credit.Allows(customer, price.Total))
            {
                _bus.Publish(new CreditRefused(order.Id, customer.Id, _credit.LimitFor(customer)));
                return;
            }

            var invoice = new Invoice(_ids.Next("INV"), order.Id, customer.Id)
            {
                Goods = price.Goods,
                Discount = price.Discount,
                Shipping = price.Shipping,
                Tax = price.Tax,
                DueDate = _clock.Now.Date.AddDays(DaysToPay),
            };
            _invoices.Save(invoice);
            order.InvoiceId = invoice.Id;
            order.Status = OrderStatus.Invoiced;
            _orders.Save(order);
            _bus.Publish(new InvoiceIssued(order.Id, invoice.Id, invoice.Total));
        }
    }
}
