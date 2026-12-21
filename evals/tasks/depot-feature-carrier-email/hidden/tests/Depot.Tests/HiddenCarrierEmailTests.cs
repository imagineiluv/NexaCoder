using System;
using System.IO;
using System.Linq;
using Depot.App;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Depot.Orders;
using Xunit;

namespace Depot.Tests
{
    public class HiddenCarrierEmailTests
    {
        static Carrier Sample(string email) => new("CAR-1") { Name = "Quick", Phone = "02-123", MaxKilos = 20, FeePerParcel = 3000, Email = email };

        [Theory]
        [InlineData("", true)]
        [InlineData("team@quick.example", true)]
        [InlineData("nobody", false)]
        public void The_email_is_checked_like_that_of_a_supplier(string email, bool valid) =>
            Assert.Equal(!valid, CarrierValidator.Check(Sample(email)).Contains("Email is not an email address."));

        [Fact]
        public void The_exchange_file_keeps_the_email()
        {
            var writer = new StringWriter();
            CarrierCsv.Write(writer, new[] { Sample("team@quick.example") });
            Assert.Contains("email", writer.ToString().Split('\n')[0].Trim().Split(','));
            Assert.Equal("team@quick.example", CarrierCsv.Read(new StringReader(writer.ToString())).Single().Email);
        }
    }
}
