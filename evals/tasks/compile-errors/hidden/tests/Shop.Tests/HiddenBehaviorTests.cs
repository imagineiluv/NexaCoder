using System;
using Xunit;

namespace Shop.Tests
{
    public class HiddenBehaviorTests
    {
        [Fact]
        public void Stock_still_cannot_go_below_zero()
        {
            var inventory = new Inventory();
            inventory.Add("Pen", 1);

            Assert.Throws<InvalidOperationException>(() => inventory.Remove("Pen", 2));
        }

        [Fact]
        public void A_new_customer_has_spent_nothing() => Assert.Equal(0m, new Customer("Lee").TotalSpent);
    }
}
