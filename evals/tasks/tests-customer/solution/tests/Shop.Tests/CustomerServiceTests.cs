using Xunit;

namespace Shop.Tests
{
    public class CustomerServiceTests
    {
        static CustomerGrade GradeAfter(decimal spent)
        {
            var customer = new Customer("Kim");
            new CustomerService().RecordPurchase(customer, spent);
            return customer.Grade;
        }

        [Fact]
        public void Basic_just_below_300000() => Assert.Equal(CustomerGrade.Basic, GradeAfter(299999m));

        [Fact]
        public void Silver_from_300000() => Assert.Equal(CustomerGrade.Silver, GradeAfter(300000m));

        [Fact]
        public void Silver_just_below_1000000() => Assert.Equal(CustomerGrade.Silver, GradeAfter(999999m));

        [Fact]
        public void Gold_from_1000000() => Assert.Equal(CustomerGrade.Gold, GradeAfter(1000000m));
    }
}
