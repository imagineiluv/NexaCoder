using System;
using System.Collections.Generic;

namespace Shop
{
    /// <summary>Keeps the items that were used last.</summary>
    public sealed class LruCache<TKey, TValue>
    {
        readonly int _capacity;
        readonly Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>> _nodes = new();
        readonly LinkedList<KeyValuePair<TKey, TValue>> _used = new(); // the last used first

        public LruCache(int capacity)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _capacity = capacity;
        }

        public int Count => _nodes.Count;

        public void Set(TKey key, TValue value)
        {
            if (_nodes.TryGetValue(key, out var old)) _used.Remove(old);
            else if (_nodes.Count == _capacity)
            {
                _nodes.Remove(_used.Last.Value.Key);
                _used.RemoveLast();
            }

            _nodes[key] = _used.AddFirst(new KeyValuePair<TKey, TValue>(key, value));
        }

        public bool TryGet(TKey key, out TValue value)
        {
            if (!_nodes.TryGetValue(key, out var node))
            {
                value = default;
                return false;
            }

            _used.Remove(node);
            _used.AddFirst(node);
            value = node.Value.Value;
            return true;
        }
    }
}
