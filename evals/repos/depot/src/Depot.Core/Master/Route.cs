namespace Depot.Core
{
    /// <summary>A round of stops driven every week.</summary>
    public sealed class Route : Entity
    {
        public Route(string id) : base(id) { }

        public string Code { get; set; } = "";
        /// <summary>1 is Monday.</summary>
        public int Weekday { get; set; }
        public int Stops { get; set; }
        public decimal Kilometers { get; set; }
        public bool Overnight { get; set; }
    }
}
