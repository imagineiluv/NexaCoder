using System;
using Depot.Core;

namespace Depot.Orders
{
    /// <summary>One reason for a discount. The percents of all rules are added up by PriceCalculator, up to discount.maxPercent.</summary>
    public interface IDiscountRule
    {
        string Name { get; }
        decimal PercentFor(Customer customer, Order order);
    }

    public sealed class GradeDiscount : IDiscountRule
    {
        readonly Settings _settings;

        public GradeDiscount(Settings settings) => _settings = settings;

        public string Name => "grade";

        public decimal PercentFor(Customer customer, Order order) => customer.Grade switch
        {
            CustomerGrade.Silver => _settings.Number("discount.grade.silver"),
            CustomerGrade.Gold => _settings.Number("discount.grade.gold"),
            _ => 0,
        };
    }

    /// <summary>For many pieces in one order, whatever they are.</summary>
    public sealed class VolumeDiscount : IDiscountRule
    {
        readonly Settings _settings;

        public VolumeDiscount(Settings settings) => _settings = settings;

        public string Name => "volume";

        public decimal PercentFor(Customer customer, Order order) =>
            order.Quantity >= _settings.Whole("discount.volume.quantity") ? _settings.Number("discount.volume.percent") : 0;
    }

    /// <summary>The clearance in January and July.</summary>
    public sealed class SeasonDiscount : IDiscountRule
    {
        readonly IClock _clock;

        public SeasonDiscount(IClock clock) => _clock = clock;

        public string Name => "season";

        public decimal PercentFor(Customer customer, Order order) => _clock.Now.Month is 1 or 7 ? 5 : 0;
    }
}
