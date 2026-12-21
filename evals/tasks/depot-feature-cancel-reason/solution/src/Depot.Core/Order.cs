using System;
using System.Collections.Generic;
using System.Linq;

namespace Depot.Core
{
    public enum OrderStatus
    {
        New,
        Waiting,
        Reserved,
        Invoiced,
        Paid,
        Shipped,
        Cancelled,
    }

    public enum PaymentMethod
    {
        Card,
        Transfer,
        Credit,
    }

    public sealed class OrderLine
    {
        public OrderLine(string productId, int quantity, decimal unitPrice)
        {
            ProductId = productId;
            Quantity = quantity;
            UnitPrice = unitPrice;
        }

        public string ProductId { get; }
        public int Quantity { get; }

        /// <summary>The price when the order was placed; later price changes do not touch it.</summary>
        public decimal UnitPrice { get; }

        public decimal Amount => UnitPrice * Quantity;
    }

    public sealed class Order : Entity
    {
        readonly List<OrderLine> _lines = new();

        public Order(string id, string customerId) : base(id) => CustomerId = customerId;

        public string CustomerId { get; }
        public IReadOnlyList<OrderLine> Lines => _lines;
        public OrderStatus Status { get; set; } = OrderStatus.New;
        public PaymentMethod Method { get; set; }
        public string Region { get; set; } = "";
        public string? InvoiceId { get; set; }
        public string? TrackingNumber { get; set; }
        public DateTime? PaidAt { get; set; }
        public string CancelReason { get; set; } = "";

        public int Quantity => _lines.Sum(l => l.Quantity);

        public void Add(OrderLine line)
        {
            if (Status != OrderStatus.New) throw new DomainException("ORDER_CLOSED", $"Order {Id} is {Status}; lines cannot be added.");
            _lines.Add(line);
        }
    }
}
