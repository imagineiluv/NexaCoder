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

        /// <summary>Takes the lines out of stock, records the purchase and marks the order paid.</summary>
        public void Pay(Order order)
        {
            if (order.Status != OrderStatus.Open) throw new InvalidOperationException("Only an open order can be paid.");
            foreach (var line in order.Lines)
                _inventory.Remove(line.Product, line.Quantity);
            _customers.RecordPurchase(order.Customer, order.Total);
            order.Status = OrderStatus.Paid;
        }
    }
}
