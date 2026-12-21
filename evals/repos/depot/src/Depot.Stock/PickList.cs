using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Stock
{
    public sealed record PickStep(string OrderId, string ProductId, int Quantity);

    /// <summary>The walk through the warehouse: steps sorted by product so that nobody walks twice to the same shelf.</summary>
    public sealed class PickList
    {
        readonly Queue<PickStep> _steps;

        public PickList(IEnumerable<Order> orders) =>
            _steps = new Queue<PickStep>(orders
                .SelectMany(o => o.Lines.Select(l => new PickStep(o.Id, l.ProductId, l.Quantity)))
                .OrderBy(s => s.ProductId, StringComparer.Ordinal)
                .ThenBy(s => s.OrderId, StringComparer.Ordinal));

        public int Remaining => _steps.Count;

        /// <summary>The next steps for one picker, at most <paramref name="count"/>.</summary>
        public IReadOnlyList<PickStep> Take(int count)
        {
            var steps = new List<PickStep>();
            while (steps.Count < count && _steps.Count > 0) steps.Add(_steps.Dequeue());
            return steps;
        }
    }
}
