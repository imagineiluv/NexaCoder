using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    /// <summary>Tax on the taxed goods after their share of the discount, and on shipping.</summary>
    public sealed class TaxCalculator
    {
        readonly ProductRepository _products;
        readonly Settings _settings;

        public TaxCalculator(ProductRepository products, Settings settings)
        {
            _products = products;
            _settings = settings;
        }

        public decimal For(Order order, decimal goods, decimal discount, decimal shipping)
        {
            decimal taxed = order.Lines.Where(l => !_products.Get(l.ProductId).TaxFree).Sum(l => l.Amount);
            decimal share = goods == 0 ? 0 : discount * taxed / goods;
            return Rounding.Tax((taxed - share + shipping) * _settings.Number("tax.percent") / 100m);
        }
    }
}
