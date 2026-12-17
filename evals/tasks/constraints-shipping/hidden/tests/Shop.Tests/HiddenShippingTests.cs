using Xunit;

namespace Shop.Tests
{
    public class HiddenShippingTests
    {
        static decimal Fee(decimal total, bool remote) => new ShippingPolicy().Fee(total, remote);

        [Fact]
        public void Free_from_50000() => Assert.Equal(0m, Fee(50000m, false));

        [Fact]
        public void Base_fee_below_50000() => Assert.Equal(3000m, Fee(49999m, false));

        [Fact]
        public void Remote_areas_pay_5000_more() => Assert.Equal(8000m, Fee(10000m, true));

        [Fact]
        public void Remote_areas_pay_5000_even_when_free() => Assert.Equal(5000m, Fee(60000m, true));
    }
}
