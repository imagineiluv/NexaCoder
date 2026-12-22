using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class CarrierTests
    {
        static Carrier Sample(string id) => new(id) { Name = "Name one", Phone = "Phone one", MaxKilos = 10, FeePerParcel = 1, Weekends = true };

        static CarrierService Service(out CarrierRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new CarrierRepository(clock);
            return new CarrierService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Name_is_checked_1()
        {
            var carrier = Sample("CAR-1");
            carrier.Name = "";
            Assert.Contains("Name is needed.", CarrierValidator.Check(carrier));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var carrier = Sample("CAR-1");
            carrier.Name = new string('x', 41);
            Assert.Contains("Name has at most 40 characters.", CarrierValidator.Check(carrier));
        }

        [Fact]
        public void Phone_is_checked_3()
        {
            var carrier = Sample("CAR-1");
            carrier.Phone = "";
            Assert.Contains("Phone is needed.", CarrierValidator.Check(carrier));
        }

        [Fact]
        public void Phone_is_checked_4()
        {
            var carrier = Sample("CAR-1");
            carrier.Phone = new string('x', 21);
            Assert.Contains("Phone has at most 20 characters.", CarrierValidator.Check(carrier));
        }

        [Fact]
        public void MaxKilos_is_checked_5()
        {
            var carrier = Sample("CAR-1");
            carrier.MaxKilos = 0;
            Assert.Contains("Max kilos must be more than zero.", CarrierValidator.Check(carrier));
        }

        [Fact]
        public void FeePerParcel_is_checked_6()
        {
            var carrier = Sample("CAR-1");
            carrier.FeePerParcel = -1;
            Assert.Contains("Fee per parcel must be at least 0.", CarrierValidator.Check(carrier));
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
            service.Save(Sample("CAR-1"));
            Assert.Equal("CARRIER_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("CAR-2"))).Code);
            service.Retire("CAR-1");
            service.Save(Sample("CAR-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
