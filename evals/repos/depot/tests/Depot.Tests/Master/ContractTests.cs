using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class ContractTests
    {
        static Contract Sample(string id) => new(id) { Number = "Number one", SupplierId = "SupplierId one", Start = new DateTime(2026, 1, 5), End = new DateTime(2026, 12, 31), DiscountPercent = 0, Exclusive = true };

        static ContractService Service(out ContractRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new ContractRepository(clock);
            return new ContractService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Number_is_checked_1()
        {
            var contract = Sample("CON-1");
            contract.Number = "";
            Assert.Contains("Number is needed.", ContractValidator.Check(contract));
        }

        [Fact]
        public void Number_is_checked_2()
        {
            var contract = Sample("CON-1");
            contract.Number = new string('x', 31);
            Assert.Contains("Number has at most 30 characters.", ContractValidator.Check(contract));
        }

        [Fact]
        public void SupplierId_is_checked_3()
        {
            var contract = Sample("CON-1");
            contract.SupplierId = "";
            Assert.Contains("Supplier id is needed.", ContractValidator.Check(contract));
        }

        [Fact]
        public void End_is_checked_4()
        {
            var contract = Sample("CON-1");
            contract.End = new DateTime(2025, 1, 1);
            Assert.Contains("End cannot be before start.", ContractValidator.Check(contract));
        }

        [Fact]
        public void DiscountPercent_is_checked_5()
        {
            var contract = Sample("CON-1");
            contract.DiscountPercent = 41;
            Assert.Contains("Discount percent must be between 0 and 40.", ContractValidator.Check(contract));
        }

        [Fact]
        public void Export_and_import_keep_every_value()
        {
            var service = Service(out _);
            service.Save(Sample(service.NewId()));
            var csv = service.Export();
            var other = Service(out var items);
            Assert.Equal(1, other.Import(csv));
            Assert.Equal(csv, other.Export());
            Assert.Equal(1, items.Count);
        }

        [Fact]
        public void A_retired_one_makes_room_for_another()
        {
            var service = Service(out var items);
            service.Save(Sample("CON-1"));
            Assert.Equal("CONTRACT_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("CON-2"))).Code);
            service.Retire("CON-1");
            service.Save(Sample("CON-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
