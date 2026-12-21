using System;
using System.Collections.Generic;

namespace Depot.Core
{
    /// <summary>The value of every setting when neither the environment nor depot.ini gives one.</summary>
    public static class SettingDefaults
    {
        public static readonly IReadOnlyDictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["credit.limit.default"] = "500000",
            ["credit.limit.silver"] = "2000000",
            ["credit.limit.gold"] = "5000000",
            ["credit.overdueDays"] = "30",
            ["discount.grade.silver"] = "3",
            ["discount.grade.gold"] = "5",
            ["discount.volume.quantity"] = "50",
            ["discount.volume.percent"] = "4",
            ["discount.maxPercent"] = "12",
            ["shipping.base"] = "3000",
            ["shipping.perKilo"] = "400",
            ["shipping.freeFrom"] = "100000",
            ["shipping.remoteSurcharge"] = "5000",
            ["tax.percent"] = "10",
            ["points.percent.default"] = "1",
            ["points.percent.gold"] = "2",
            ["payment.cardMaximum"] = "3000000",
            ["stock.reorderCover"] = "2",
            ["notify.lowStock"] = "true",
            ["returns.days"] = "14",
            ["returns.restockFeePercent"] = "10",
        };
    }
}
