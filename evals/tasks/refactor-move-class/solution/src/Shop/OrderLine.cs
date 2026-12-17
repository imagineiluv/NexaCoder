namespace Shop
{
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
}
