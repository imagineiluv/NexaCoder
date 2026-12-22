using System;

namespace Depot.Core
{
    /// <summary>Anything stored in a repository: it has an id that never changes.</summary>
    public abstract class Entity
    {
        protected Entity(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("An id is needed.", nameof(id));
            Id = id.Trim();
        }

        public string Id { get; }
        public DateTime CreatedAt { get; set; }

        /// <summary>Entities are never deleted, only made inactive, because orders keep pointing at them.</summary>
        public bool Active { get; set; } = true;

        public override string ToString() => $"{GetType().Name} {Id}";
    }
}
