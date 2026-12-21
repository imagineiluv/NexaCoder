using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    /// <summary>A base fee plus a fee per started kilo. Free from shipping.freeFrom, except the surcharge for remote regions.</summary>
    public sealed class ShippingFee
    {
        static readonly HashSet<string> Remote = new(StringComparer.OrdinalIgnoreCase) { "Jeju", "Ulleung", "Baengnyeong" };

        readonly ProductRepository _products;
        readonly Settings _settings;

        public ShippingFee(ProductRepository products, Settings settings)
        {
            _products = products;
            _settings = settings;
        }

        /// <param name="goods">What the customer pays for the goods, after discounts.</param>
        public decimal For(Order order, decimal goods)
        {
            decimal surcharge = Remote.Contains(order.Region) ? _settings.Number("shipping.remoteSurcharge") : 0;
            if (goods >= _settings.Number("shipping.freeFrom")) return surcharge;
            decimal weight = order.Lines.Sum(l => _products.Get(l.ProductId).WeightKg * l.Quantity);
            return _settings.Number("shipping.base") + Math.Ceiling(weight) * _settings.Number("shipping.perKilo") + surcharge;
        }
    }
}
