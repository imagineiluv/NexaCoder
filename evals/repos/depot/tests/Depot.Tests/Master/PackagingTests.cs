using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class PackagingTests
    {
        static Packaging Sample(string id) => new(id) { Name = "Name one", LengthCm = 10, WidthCm = 10, HeightCm = 10, Cost = 1, Reusable = true };

        static PackagingService Service(out PackagingRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new PackagingRepository(clock);
            return new PackagingService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Name_is_checked_1()
        {
            var packaging = Sample("PAC-1");
            packaging.Name = "";
            Assert.Contains("Name is needed.", PackagingValidator.Check(packaging));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var packaging = Sample("PAC-1");
            packaging.Name = new string('x', 41);
            Assert.Contains("Name has at most 40 characters.", PackagingValidator.Check(packaging));
        }

        [Fact]
        public void LengthCm_is_checked_3()
        {
            var packaging = Sample("PAC-1");
            packaging.LengthCm = 0;
            Assert.Contains("Length cm must be more than zero.", PackagingValidator.Check(packaging));
        }

        [Fact]
        public void WidthCm_is_checked_4()
        {
            var packaging = Sample("PAC-1");
            packaging.WidthCm = 0;
            Assert.Contains("Width cm must be more than zero.", PackagingValidator.Check(packaging));
        }

        [Fact]
        public void HeightCm_is_checked_5()
        {
            var packaging = Sample("PAC-1");
            packaging.HeightCm = 0;
            Assert.Contains("Height cm must be more than zero.", PackagingValidator.Check(packaging));
        }

        [Fact]
        public void Cost_is_checked_6()
        {
            var packaging = Sample("PAC-1");
            packaging.Cost = -1;
            Assert.Contains("Cost must be at least 0.", PackagingValidator.Check(packaging));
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
            service.Save(Sample("PAC-1"));
            Assert.Equal("PACKAGING_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("PAC-2"))).Code);
            service.Retire("PAC-1");
            service.Save(Sample("PAC-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
