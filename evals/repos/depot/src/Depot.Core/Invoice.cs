using System;

namespace Depot.Core
{
    public sealed class Invoice : Entity
    {
        public Invoice(string id, string orderId, string customerId) : base(id)
        {
            OrderId = orderId;
            CustomerId = customerId;
        }

        public string OrderId { get; }
        public string CustomerId { get; }
        public decimal Goods { get; set; }
        public decimal Discount { get; set; }
        public decimal Shipping { get; set; }
        public decimal Tax { get; set; }
        public decimal Total => Goods - Discount + Shipping + Tax;
        public DateTime DueDate { get; set; }
        public bool Paid { get; set; }
        public string PaidThrough { get; set; } = "";
    }
}
