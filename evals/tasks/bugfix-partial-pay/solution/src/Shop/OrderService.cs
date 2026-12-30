using System;
using System.Linq;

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
            foreach (var product in order.Lines.GroupBy(l => l.Product, StringComparer.OrdinalIgnoreCase))
            {
                int wanted = product.Sum(l => l.Quantity);
                int stock = _inventory.StockOf(product.Key);
                if (stock < wanted) throw new InvalidOperationException($"Only {stock} of {product.Key} in stock.");
            }

            foreach (var line in order.Lines)
                _inventory.Remove(line.Product, line.Quantity);
            _customers.RecordPurchase(order.Customer, Total(order));
            order.Status = OrderStatus.Paid;
        }
    }
}
