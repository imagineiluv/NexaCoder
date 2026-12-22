using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public interface IRepository<T> where T : Entity
    {
        int Count { get; }
        T Get(string id);
        T? Find(string id);
        IEnumerable<T> All();
        void Save(T entity);
    }

    /// <summary>Keeps entities in memory, in the order they were first saved. Ids are compared without case.</summary>
    public class MemoryRepository<T> : IRepository<T> where T : Entity
    {
        readonly Dictionary<string, T> _byId = new(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _order = new();
        readonly IClock _clock;

        public MemoryRepository(IClock clock) => _clock = clock;

        public int Count => _order.Count;

        public T Get(string id) => Find(id) ?? throw new DomainException("NOT_FOUND", $"{typeof(T).Name} {id} does not exist.");

        public T? Find(string id) => _byId.TryGetValue(id, out var found) ? found : null;

        public IEnumerable<T> All() => _order.Select(id => _byId[id]);

        public virtual void Save(T entity)
        {
            if (!_byId.ContainsKey(entity.Id))
            {
                _order.Add(entity.Id);
                if (entity.CreatedAt == default) entity.CreatedAt = _clock.Now;
            }

            _byId[entity.Id] = entity;
        }
    }
}
