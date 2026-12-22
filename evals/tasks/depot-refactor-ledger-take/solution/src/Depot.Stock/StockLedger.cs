using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Stock
{
    public sealed record StockMove(DateTime At, string ProductId, int Change, string Reason);

    /// <summary>What is on the shelves, and how much of it is promised to orders. Every change of the shelves is written down.</summary>
    public sealed class StockLedger
    {
        readonly Dictionary<string, int> _onHand = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Dictionary<string, int>> _reserved = new(StringComparer.OrdinalIgnoreCase);
        readonly List<StockMove> _moves = new();
        readonly EventBus _bus;
        readonly IClock _clock;

        public StockLedger(EventBus bus, IClock clock)
        {
            _bus = bus;
            _clock = clock;
        }

        public IReadOnlyList<StockMove> Moves => _moves;
        public IEnumerable<string> Products => _onHand.Keys;

        public int OnHand(string productId) => _onHand.TryGetValue(productId, out var quantity) ? quantity : 0;

        public int Reserved(string productId) => _reserved.Values.Sum(r => r.TryGetValue(productId, out var quantity) ? quantity : 0);

        public int Available(string productId) => OnHand(productId) - Reserved(productId);

        public void Receive(string productId, int quantity, string reason)
        {
            if (quantity <= 0) throw new DomainException("QUANTITY", "Only a positive quantity can be received.");
            Move(productId, quantity, reason);
        }

        /// <summary>Takes goods off the shelves.</summary>
        public void Withdraw(string productId, int quantity, string reason)
        {
            if (quantity <= 0) throw new DomainException("QUANTITY", "Only a positive quantity can be taken.");
            if (OnHand(productId) < quantity) throw new DomainException("STOCK", $"Only {OnHand(productId)} of {productId} on hand, {quantity} needed.");
            Move(productId, -quantity, reason);
        }

        public void Reserve(string orderId, string productId, int quantity)
        {
            if (Available(productId) < quantity) throw new DomainException("STOCK", $"Only {Available(productId)} of {productId} available, {quantity} needed.");
            if (!_reserved.TryGetValue(orderId, out var products)) _reserved[orderId] = products = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            products.TryGetValue(productId, out var before);
            products[productId] = before + quantity;
        }

        /// <summary>Gives back everything promised to the order.</summary>
        public void Release(string orderId) => _reserved.Remove(orderId);

        void Move(string productId, int change, string reason)
        {
            _onHand[productId] = OnHand(productId) + change;
            _moves.Add(new StockMove(_clock.Now, productId, change, reason));
            _bus.Publish(new StockLevelChanged(productId, OnHand(productId)));
        }
    }
}
