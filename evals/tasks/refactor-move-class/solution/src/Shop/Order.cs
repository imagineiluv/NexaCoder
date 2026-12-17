using System.Collections.Generic;

namespace Shop
{
    public enum OrderStatus
    {
        Open,
        Paid,
        Cancelled,
    }

    public sealed class Order
    {
        public Order(Customer customer)
        {
            Customer = customer;
        }

        public Customer Customer { get; }

        public List<OrderLine> Lines { get; } = new List<OrderLine>();

        public OrderStatus Status { get; set; } = OrderStatus.Open;
    }
}
