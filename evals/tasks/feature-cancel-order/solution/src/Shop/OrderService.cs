using System;

namespace Shop
{
    public sealed class OrderService
    {
        readonly Inventory _inventory;
        readonly CustomerService _customers;

        public OrderService(Inventory inventory, CustomerService customers)
        {
            _inventory = inventory;
            _customers = customers;
        }

        /// <summary>Sum of price times quantity over the order's lines.</summary>
        public decimal Total(Order order)
        {
            decimal total = 0;
            foreach (var line in order.Lines)
                total += line.Price * line.Quantity;
            return total;
        }

        /// <summary>Takes the lines out of stock, records the purchase and marks the order paid.</summary>
        public void Pay(Order order)
        {
            if (order.Status != OrderStatus.Open) throw new InvalidOperationException("Only an open order can be paid.");
            foreach (var line in order.Lines)
                _inventory.Remove(line.Product, line.Quantity);
            _customers.RecordPurchase(order.Customer, Total(order));
            order.Status = OrderStatus.Paid;
        }

        /// <summary>Cancels an order. A paid order goes back into stock.</summary>
        public void Cancel(Order order)
        {
            if (order.Status == OrderStatus.Cancelled) throw new InvalidOperationException("The order is already cancelled.");
            if (order.Status == OrderStatus.Paid)
            {
                foreach (var line in order.Lines)
                    _inventory.Add(line.Product, line.Quantity);
            }

            order.Status = OrderStatus.Cancelled;
        }
    }
}
