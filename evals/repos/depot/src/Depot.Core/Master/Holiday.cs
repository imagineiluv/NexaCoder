using System;

namespace Depot.Core
{
    /// <summary>A day or a few days without deliveries.</summary>
    public sealed class Holiday : Entity
    {
        public Holiday(string id) : base(id) { }

        public string Name { get; set; } = "";
        public DateTime First { get; set; }
        public DateTime Last { get; set; }
        public string Region { get; set; } = "";
        public bool Yearly { get; set; }
    }
}
