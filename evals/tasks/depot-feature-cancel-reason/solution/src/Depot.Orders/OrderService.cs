using System.Collections.Generic;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    public sealed record OrderRequestLine(string ProductId, int Quantity);

    /// <summary>Takes orders. What happens to an order next is decided by the modules that listen for OrderPlaced.</summary>
    public sealed class OrderService
    {
        readonly CustomerRepository _customers;
        readonly ProductRepository _products;
        readonly OrderRepository _orders;
        readonly IdGenerator _ids;
        readonly EventBus _bus;

        public OrderService(CustomerRepository customers, ProductRepository products, OrderRepository orders, IdGenerator ids, EventBus bus)
        {
            _customers = customers;
            _products = products;
            _orders = orders;
            _ids = ids;
            _bus = bus;
        }

        public Order Place(string customerId, IReadOnlyList<OrderRequestLine> lines, PaymentMethod method, string? region = null)
        {
            var customer = _customers.Get(customerId);
            if (!customer.Active) throw new DomainException("CUSTOMER_INACTIVE", $"Customer {customer.Id} is not active.");
            if (lines.Count == 0) throw new DomainException("ORDER_EMPTY", "An order needs at least one line.");

            var order = new Order(_ids.Next("ORD"), customer.Id) { Method = method, Region = region ?? customer.Region };
            foreach (var line in lines)
            {
                if (line.Quantity <= 0) throw new DomainException("QUANTITY", $"{line.ProductId}: the quantity must be positive.");
                var product = _products.Get(line.ProductId);
                if (!product.Active) throw new DomainException("PRODUCT_INACTIVE", $"Product {product.Id} is no longer sold.");
                order.Add(new OrderLine(product.Id, line.Quantity, product.Price));
            }

            _orders.Save(order);
            _bus.Publish(new OrderPlaced(order.Id));
            return order;
        }

        public void Cancel(string orderId, string reason)
        {
            var order = _orders.Get(orderId);
            if (order.Status is OrderStatus.Shipped or OrderStatus.Cancelled)
            {
                throw new DomainException("ORDER_CLOSED", $"Order {order.Id} is {order.Status} and cannot be cancelled.");
            }

            order.Status = OrderStatus.Cancelled;
            order.CancelReason = reason;
            _orders.Save(order);
            _bus.Publish(new OrderCancelled(order.Id, reason));
        }

        public IReadOnlyList<Order> Open(string customerId) =>
            _orders.Of(customerId).Where(o => o.Status is not (OrderStatus.Shipped or OrderStatus.Cancelled)).ToList();
    }
}
