using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class ShelfTests
    {
        static Shelf Sample(string id) => new(id) { Code = "AB-12", ZoneId = "ZoneId one", Level = 0, MaxKilos = 10, Blocked = true };

        static ShelfService Service(out ShelfRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new ShelfRepository(clock);
            return new ShelfService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Code_is_checked_1()
        {
            var shelf = Sample("SHE-1");
            shelf.Code = "12-AB";
            Assert.Contains("Code must look like AB-12.", ShelfValidator.Check(shelf));
        }

        [Fact]
        public void ZoneId_is_checked_2()
        {
            var shelf = Sample("SHE-1");
            shelf.ZoneId = "";
            Assert.Contains("Zone id is needed.", ShelfValidator.Check(shelf));
        }

        [Fact]
        public void Level_is_checked_3()
        {
            var shelf = Sample("SHE-1");
            shelf.Level = 13;
            Assert.Contains("Level must be between 0 and 12.", ShelfValidator.Check(shelf));
        }

        [Fact]
        public void MaxKilos_is_checked_4()
        {
            var shelf = Sample("SHE-1");
            shelf.MaxKilos = 0;
            Assert.Contains("Max kilos must be more than zero.", ShelfValidator.Check(shelf));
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
            service.Save(Sample("SHE-1"));
            Assert.Equal("SHELF_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("SHE-2"))).Code);
            service.Retire("SHE-1");
            service.Save(Sample("SHE-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
