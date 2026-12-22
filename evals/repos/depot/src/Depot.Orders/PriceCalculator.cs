using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Orders
{
    public sealed record Price(decimal Goods, decimal Discount, decimal Shipping, decimal Tax)
    {
        public decimal Total => Goods - Discount + Shipping + Tax;
    }

    public sealed class PriceCalculator
    {
        readonly IReadOnlyList<IDiscountRule> _rules;
        readonly ShippingFee _shipping;
        readonly TaxCalculator _tax;
        readonly Settings _settings;

        public PriceCalculator(IEnumerable<IDiscountRule> rules, ShippingFee shipping, TaxCalculator tax, Settings settings)
        {
            _rules = rules.ToList();
            _shipping = shipping;
            _tax = tax;
            _settings = settings;
        }

        public Price For(Customer customer, Order order)
        {
            decimal goods = order.Lines.Sum(l => l.Amount);
            decimal percent = Math.Min(_rules.Sum(r => r.PercentFor(customer, order)), _settings.Number("discount.maxPercent"));
            decimal discount = Rounding.Price(goods * percent / 100m);
            decimal shipping = _shipping.For(order, goods - discount);
            return new Price(goods, discount, shipping, _tax.For(order, goods, discount, shipping));
        }
    }
}
