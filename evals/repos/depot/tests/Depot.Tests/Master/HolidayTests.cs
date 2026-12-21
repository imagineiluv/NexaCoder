using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class HolidayTests
    {
        static Holiday Sample(string id) => new(id) { Name = "Name one", First = new DateTime(2026, 1, 5), Last = new DateTime(2026, 12, 31), Region = "Region one", Yearly = true };

        static HolidayService Service(out HolidayRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new HolidayRepository(clock);
            return new HolidayService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Name_is_checked_1()
        {
            var holiday = Sample("HOL-1");
            holiday.Name = "";
            Assert.Contains("Name is needed.", HolidayValidator.Check(holiday));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var holiday = Sample("HOL-1");
            holiday.Name = new string('x', 41);
            Assert.Contains("Name has at most 40 characters.", HolidayValidator.Check(holiday));
        }

        [Fact]
        public void Last_is_checked_3()
        {
            var holiday = Sample("HOL-1");
            holiday.Last = new DateTime(2025, 1, 1);
            Assert.Contains("Last cannot be before first.", HolidayValidator.Check(holiday));
        }

        [Fact]
        public void Region_is_checked_4()
        {
            var holiday = Sample("HOL-1");
            holiday.Region = new string('x', 31);
            Assert.Contains("Region has at most 30 characters.", HolidayValidator.Check(holiday));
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
            service.Save(Sample("HOL-1"));
            Assert.Equal("HOLIDAY_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("HOL-2"))).Code);
            service.Retire("HOL-1");
            service.Save(Sample("HOL-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
