namespace Depot.Core
{
    /// <summary>A building with shelves.</summary>
    public sealed class Warehouse : Entity
    {
        public Warehouse(string id) : base(id) { }

        public string Code { get; set; } = "";
        public string City { get; set; } = "";
        /// <summary>Loading doors for trucks.</summary>
        public int Doors { get; set; }
        public decimal SquareMeters { get; set; }
        public bool Cooled { get; set; }
    }
}
