using System;
using System.Collections.Generic;

namespace Depot.Core
{
    /// <summary>
    /// Connects the modules without references between them: a module publishes what happened, and whoever subscribed in
    /// DepotHost is called, in the order of subscription and before Publish returns.
    /// </summary>
    public sealed class EventBus
    {
        readonly Dictionary<Type, List<Action<object>>> _handlers = new();
        readonly List<object> _history = new();

        /// <summary>Everything published so far, oldest first.</summary>
        public IReadOnlyList<object> History => _history;

        public void Subscribe<T>(Action<T> handler) where T : class
        {
            if (!_handlers.TryGetValue(typeof(T), out var list)) _handlers[typeof(T)] = list = new List<Action<object>>();
            list.Add(e => handler((T)e));
        }

        public void Publish<T>(T happened) where T : class
        {
            _history.Add(happened);
            if (!_handlers.TryGetValue(typeof(T), out var list)) return;
            foreach (var handler in list.ToArray()) handler(happened);
        }
    }
}
