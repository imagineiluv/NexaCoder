using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class RouteTests
    {
        static Route Sample(string id) => new(id) { Code = "AB-12", Weekday = 1, Stops = 1, Kilometers = 10, Overnight = true };

        static RouteService Service(out RouteRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new RouteRepository(clock);
            return new RouteService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Code_is_checked_1()
        {
            var route = Sample("ROU-1");
            route.Code = "12-AB";
            Assert.Contains("Code must look like AB-12.", RouteValidator.Check(route));
        }

        [Fact]
        public void Weekday_is_checked_2()
        {
            var route = Sample("ROU-1");
            route.Weekday = 8;
            Assert.Contains("Weekday must be between 1 and 7.", RouteValidator.Check(route));
        }

        [Fact]
        public void Stops_is_checked_3()
        {
            var route = Sample("ROU-1");
            route.Stops = 51;
            Assert.Contains("Stops must be between 1 and 50.", RouteValidator.Check(route));
        }

        [Fact]
        public void Kilometers_is_checked_4()
        {
            var route = Sample("ROU-1");
            route.Kilometers = 0;
            Assert.Contains("Kilometers must be more than zero.", RouteValidator.Check(route));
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
            service.Save(Sample("ROU-1"));
            Assert.Equal("ROUTE_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("ROU-2"))).Code);
            service.Retire("ROU-1");
            service.Save(Sample("ROU-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
