using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class WarehouseTests
    {
        static Warehouse Sample(string id) => new(id) { Code = "AB-12", City = "City one", Doors = 1, SquareMeters = 10, Cooled = true };

        static WarehouseService Service(out WarehouseRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new WarehouseRepository(clock);
            return new WarehouseService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Code_is_checked_1()
        {
            var warehouse = Sample("WAR-1");
            warehouse.Code = "12-AB";
            Assert.Contains("Code must look like AB-12.", WarehouseValidator.Check(warehouse));
        }

        [Fact]
        public void City_is_checked_2()
        {
            var warehouse = Sample("WAR-1");
            warehouse.City = "";
            Assert.Contains("City is needed.", WarehouseValidator.Check(warehouse));
        }

        [Fact]
        public void City_is_checked_3()
        {
            var warehouse = Sample("WAR-1");
            warehouse.City = new string('x', 41);
            Assert.Contains("City has at most 40 characters.", WarehouseValidator.Check(warehouse));
        }

        [Fact]
        public void Doors_is_checked_4()
        {
            var warehouse = Sample("WAR-1");
            warehouse.Doors = 61;
            Assert.Contains("Doors must be between 1 and 60.", WarehouseValidator.Check(warehouse));
        }

        [Fact]
        public void SquareMeters_is_checked_5()
        {
            var warehouse = Sample("WAR-1");
            warehouse.SquareMeters = 0;
            Assert.Contains("Square meters must be more than zero.", WarehouseValidator.Check(warehouse));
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
            service.Save(Sample("WAR-1"));
            Assert.Equal("WAREHOUSE_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("WAR-2"))).Code);
            service.Retire("WAR-1");
            service.Save(Sample("WAR-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
