using System.Collections.Generic;
using System.Linq;

namespace Shop
{
    public enum OrderStatus
    {
        Open,
        Paid,
        Cancelled,
    }

    public sealed class OrderLine
    {
        public OrderLine(string product, decimal price, int quantity)
        {
            Product = product;
            Price = price;
            Quantity = quantity;
        }

        public string Product { get; }

        /// <summary>Price of one item.</summary>
        public decimal Price { get; }

        public int Quantity { get; }
    }

    public sealed class Order
    {
        public Order(Customer customer)
        {
            Customer = customer;
        }

        public Customer Customer { get; }

        public List<OrderLine> Lines { get; } = new List<OrderLine>();

        /// <summary>Sum of price times quantity over the lines.</summary>
        public decimal Total => Lines.Sum(l => l.Price * l.Quantity);

        public OrderStatus Status { get; set; } = OrderStatus.Open;
    }
}
