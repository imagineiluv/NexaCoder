namespace Depot.Core
{
    /// <summary>A place for goods in a zone.</summary>
    public sealed class Shelf : Entity
    {
        public Shelf(string id) : base(id) { }

        public string Code { get; set; } = "";
        public string ZoneId { get; set; } = "";
        /// <summary>0 is the floor.</summary>
        public int Level { get; set; }
        public decimal MaxKilos { get; set; }
        public bool Blocked { get; set; }
    }
}
