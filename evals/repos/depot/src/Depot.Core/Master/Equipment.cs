using System;

namespace Depot.Core
{
    /// <summary>A forklift, a scanner or another machine.</summary>
    public sealed class Equipment : Entity
    {
        public Equipment(string id) : base(id) { }

        public string Serial { get; set; } = "";
        public string Kind { get; set; } = "";
        public DateTime Bought { get; set; }
        public DateTime WarrantyUntil { get; set; }
        public decimal Price { get; set; }
        public bool Rented { get; set; }
    }
}
