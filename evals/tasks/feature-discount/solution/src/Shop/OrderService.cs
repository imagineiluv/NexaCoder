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

        /// <summary>Sum of price times quantity over the order's lines, 10% off from 100,000.</summary>
        public decimal Total(Order order)
        {
            decimal total = 0;
            foreach (var line in order.Lines)
                total += line.Price * line.Quantity;
            return total >= 100000m ? total * 0.9m : total;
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
    }
}
