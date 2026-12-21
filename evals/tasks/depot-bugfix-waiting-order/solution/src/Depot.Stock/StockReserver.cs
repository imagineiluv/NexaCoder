using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Stock
{
    /// <summary>Promises stock to a new order, all lines or none. An order that has to wait is tried again when goods arrive.</summary>
    public sealed class StockReserver
    {
        readonly StockLedger _ledger;
        readonly OrderRepository _orders;
        readonly EventBus _bus;

        public StockReserver(StockLedger ledger, OrderRepository orders, EventBus bus)
        {
            _ledger = ledger;
            _orders = orders;
            _bus = bus;
        }

        public void OnOrderPlaced(OrderPlaced placed) => TryReserve(_orders.Get(placed.OrderId));

        public void OnStockLevelChanged(StockLevelChanged changed)
        {
            foreach (var order in _orders.With(OrderStatus.Waiting).ToList())
            {
                if (order.Lines.Any(l => l.ProductId.Equals(changed.ProductId, StringComparison.OrdinalIgnoreCase))) TryReserve(order);
            }
        }

        public void OnOrderCancelled(OrderCancelled cancelled) => _ledger.Release(cancelled.OrderId);

        void TryReserve(Order order)
        {
            var needed = order.Lines.GroupBy(l => l.ProductId).Select(g => new KeyValuePair<string, int>(g.Key, g.Sum(l => l.Quantity))).ToList();
            foreach (var need in needed)
            {
                int missing = need.Value - _ledger.Available(need.Key);
                if (missing <= 0) continue;
                bool first = order.Status != OrderStatus.Waiting;
                order.Status = OrderStatus.Waiting;
                _orders.Save(order);
                if (first) _bus.Publish(new StockShortage(order.Id, need.Key, missing));
                return;
            }

            foreach (var need in needed) _ledger.Reserve(order.Id, need.Key, need.Value);
            order.Status = OrderStatus.Reserved;
            _orders.Save(order);
            _bus.Publish(new StockReserved(order.Id));
        }
    }
}
