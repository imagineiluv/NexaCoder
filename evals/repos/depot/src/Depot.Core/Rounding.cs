using System;

namespace Depot.Core
{
    /// <summary>Every amount in the system is in won. How an amount is rounded depends on what it is.</summary>
    public static class Rounding
    {
        /// <summary>Prices and discounts: to the nearest 10 won, halves up.</summary>
        public static decimal Price(decimal amount) => Math.Round(amount / 10m, 0, MidpointRounding.AwayFromZero) * 10m;

        /// <summary>Tax: the part below 1 won is dropped.</summary>
        public static decimal Tax(decimal amount) => Math.Floor(amount);

        /// <summary>Loyalty points: whole points, the rest is dropped.</summary>
        public static int Points(decimal points) => (int)Math.Floor(points);
    }
}
