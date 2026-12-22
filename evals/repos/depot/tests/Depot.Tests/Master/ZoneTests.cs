using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class ZoneTests
    {
        static Zone Sample(string id) => new(id) { Code = "AB-12", WarehouseId = "WarehouseId one", Aisles = 1, Celsius = -30, Restricted = true };

        static ZoneService Service(out ZoneRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new ZoneRepository(clock);
            return new ZoneService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Code_is_checked_1()
        {
            var zone = Sample("ZON-1");
            zone.Code = "12-AB";
            Assert.Contains("Code must look like AB-12.", ZoneValidator.Check(zone));
        }

        [Fact]
        public void WarehouseId_is_checked_2()
        {
            var zone = Sample("ZON-1");
            zone.WarehouseId = "";
            Assert.Contains("Warehouse id is needed.", ZoneValidator.Check(zone));
        }

        [Fact]
        public void Aisles_is_checked_3()
        {
            var zone = Sample("ZON-1");
            zone.Aisles = 81;
            Assert.Contains("Aisles must be between 1 and 80.", ZoneValidator.Check(zone));
        }

        [Fact]
        public void Celsius_is_checked_4()
        {
            var zone = Sample("ZON-1");
            zone.Celsius = 31;
            Assert.Contains("Celsius must be between -30 and 30.", ZoneValidator.Check(zone));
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
            service.Save(Sample("ZON-1"));
            Assert.Equal("ZONE_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("ZON-2"))).Code);
            service.Retire("ZON-1");
            service.Save(Sample("ZON-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
