namespace Depot.Core
{
    /// <summary>A box or a pallet.</summary>
    public sealed class Packaging : Entity
    {
        public Packaging(string id) : base(id) { }

        public string Name { get; set; } = "";
        public decimal LengthCm { get; set; }
        public decimal WidthCm { get; set; }
        public decimal HeightCm { get; set; }
        public decimal Cost { get; set; }
        public bool Reusable { get; set; }
    }
}
