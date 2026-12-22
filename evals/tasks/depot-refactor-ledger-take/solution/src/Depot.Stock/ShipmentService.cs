using System.Collections.Generic;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Stock
{
    /// <summary>Picks and ships the paid orders.</summary>
    public sealed class ShipmentService
    {
        const int StepsPerPicker = 20;

        readonly StockLedger _ledger;
        readonly OrderRepository _orders;
        readonly IdGenerator _ids;
        readonly EventBus _bus;

        public ShipmentService(StockLedger ledger, OrderRepository orders, IdGenerator ids, EventBus bus)
        {
            _ledger = ledger;
            _orders = orders;
            _ids = ids;
            _bus = bus;
        }

        public PickList PlanPicking() => new(_orders.With(OrderStatus.Paid));

        /// <summary>Works through the whole list and ships the orders on it. Returns their ids.</summary>
        public IReadOnlyList<string> ShipPaid()
        {
            var picks = PlanPicking();
            var shipped = new List<string>();
            while (picks.Remaining > 0)
            {
                foreach (var step in picks.Take(StepsPerPicker))
                {
                    _ledger.Withdraw(step.ProductId, step.Quantity, "order " + step.OrderId);
                    if (!shipped.Contains(step.OrderId)) shipped.Add(step.OrderId);
                }
            }

            foreach (var order in shipped.Select(_orders.Get))
            {
                _ledger.Release(order.Id);
                order.TrackingNumber = _ids.Next("TRK");
                order.Status = OrderStatus.Shipped;
                _orders.Save(order);
                _bus.Publish(new OrderShipped(order.Id, order.TrackingNumber));
            }

            return shipped;
        }
    }
}
