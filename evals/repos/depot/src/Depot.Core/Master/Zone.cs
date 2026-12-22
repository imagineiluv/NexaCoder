namespace Depot.Core
{
    /// <summary>A part of a warehouse with one kind of goods.</summary>
    public sealed class Zone : Entity
    {
        public Zone(string id) : base(id) { }

        public string Code { get; set; } = "";
        public string WarehouseId { get; set; } = "";
        public int Aisles { get; set; }
        /// <summary>The temperature it is kept at.</summary>
        public decimal Celsius { get; set; }
        public bool Restricted { get; set; }
    }
}
