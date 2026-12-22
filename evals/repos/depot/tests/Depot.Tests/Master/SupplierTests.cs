using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class SupplierTests
    {
        static Supplier Sample(string id) => new(id) { Name = "Name one", Email = "team@depot.example", LeadDays = 0, MinimumOrder = 1, Preferred = true };

        static SupplierService Service(out SupplierRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new SupplierRepository(clock);
            return new SupplierService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Name_is_checked_1()
        {
            var supplier = Sample("SUP-1");
            supplier.Name = "";
            Assert.Contains("Name is needed.", SupplierValidator.Check(supplier));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var supplier = Sample("SUP-1");
            supplier.Name = new string('x', 61);
            Assert.Contains("Name has at most 60 characters.", SupplierValidator.Check(supplier));
        }

        [Fact]
        public void Email_is_checked_3()
        {
            var supplier = Sample("SUP-1");
            supplier.Email = "nobody";
            Assert.Contains("Email is not an email address.", SupplierValidator.Check(supplier));
        }

        [Fact]
        public void LeadDays_is_checked_4()
        {
            var supplier = Sample("SUP-1");
            supplier.LeadDays = 121;
            Assert.Contains("Lead days must be between 0 and 120.", SupplierValidator.Check(supplier));
        }

        [Fact]
        public void MinimumOrder_is_checked_5()
        {
            var supplier = Sample("SUP-1");
            supplier.MinimumOrder = -1;
            Assert.Contains("Minimum order must be at least 0.", SupplierValidator.Check(supplier));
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
            service.Save(Sample("SUP-1"));
            Assert.Equal("SUPPLIER_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("SUP-2"))).Code);
            service.Retire("SUP-1");
            service.Save(Sample("SUP-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
