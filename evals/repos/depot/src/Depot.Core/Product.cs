namespace Depot.Core
{
    public sealed class Product : Entity
    {
        public Product(string id, string name, decimal price) : base(id)
        {
            Name = name;
            Price = price;
        }

        public string Name { get; set; }
        public string Category { get; set; } = "";
        public decimal Price { get; set; }
        public decimal WeightKg { get; set; }
        public bool TaxFree { get; set; }

        /// <summary>When the stock falls below this, more is ordered from the supplier.</summary>
        public int ReorderPoint { get; set; }

        public string SupplierId { get; set; } = "";
    }
}
