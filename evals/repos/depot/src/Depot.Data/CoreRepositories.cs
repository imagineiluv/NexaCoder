using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class CustomerRepository : MemoryRepository<Customer>
    {
        public CustomerRepository(IClock clock) : base(clock) { }

        public Customer? FindByEmail(string email) => All().FirstOrDefault(c => c.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class ProductRepository : MemoryRepository<Product>
    {
        public ProductRepository(IClock clock) : base(clock) { }

        public IEnumerable<Product> InCategory(string category) => All().Where(p => p.Active && p.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class OrderRepository : MemoryRepository<Order>
    {
        public OrderRepository(IClock clock) : base(clock) { }

        public IEnumerable<Order> Of(string customerId) => All().Where(o => o.CustomerId.Equals(customerId, StringComparison.OrdinalIgnoreCase));

        public IEnumerable<Order> With(OrderStatus status) => All().Where(o => o.Status == status);
    }

    public sealed class InvoiceRepository : MemoryRepository<Invoice>
    {
        public InvoiceRepository(IClock clock) : base(clock) { }

        public Invoice? ForOrder(string orderId) => All().FirstOrDefault(i => i.OrderId == orderId);

        public IEnumerable<Invoice> Unpaid(string customerId) => All().Where(i => !i.Paid && i.CustomerId == customerId);
    }
}
