namespace Desk.Core
{
    public sealed class Order
    {
        public Order(string id, string customer, int quantity, decimal unitPrice)
        {
            Id = id;
            Customer = customer;
            Quantity = quantity;
            UnitPrice = unitPrice;
        }

        public string Id { get; }

        public string Customer { get; }

        public int Quantity { get; set; }

        public decimal UnitPrice { get; }

        public decimal Total => Quantity * UnitPrice;
    }
}
