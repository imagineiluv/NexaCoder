using System.Collections.Generic;

namespace Shop;

public record OrderLine(string Sku, decimal Price, int Quantity);

public class OrderService
{
    private readonly List<OrderLine> _lines = new();

    public void Add(OrderLine line)
    {
        if (line.Quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(line));
        _lines.Add(line)
    }

    public decimal Total(
    {
        decimal total = 0;
        foreach (var line in _lines)
        {
            total += line.Price * line.Quantity;
        }
        return total;
    }
}
