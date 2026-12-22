using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class DriverTests
    {
        static Driver Sample(string id) => new(id) { Name = "Name one", LicenseClass = "LicenseClass one", LicenseFrom = new DateTime(2026, 1, 5), LicenseUntil = new DateTime(2026, 12, 31), Forklift = true };

        static DriverService Service(out DriverRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new DriverRepository(clock);
            return new DriverService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Name_is_checked_1()
        {
            var driver = Sample("DRI-1");
            driver.Name = "";
            Assert.Contains("Name is needed.", DriverValidator.Check(driver));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var driver = Sample("DRI-1");
            driver.Name = new string('x', 61);
            Assert.Contains("Name has at most 60 characters.", DriverValidator.Check(driver));
        }

        [Fact]
        public void LicenseClass_is_checked_3()
        {
            var driver = Sample("DRI-1");
            driver.LicenseClass = "";
            Assert.Contains("License class is needed.", DriverValidator.Check(driver));
        }

        [Fact]
        public void LicenseClass_is_checked_4()
        {
            var driver = Sample("DRI-1");
            driver.LicenseClass = new string('x', 21);
            Assert.Contains("License class has at most 20 characters.", DriverValidator.Check(driver));
        }

        [Fact]
        public void LicenseUntil_is_checked_5()
        {
            var driver = Sample("DRI-1");
            driver.LicenseUntil = new DateTime(2025, 1, 1);
            Assert.Contains("License until cannot be before licensefrom.", DriverValidator.Check(driver));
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
            service.Save(Sample("DRI-1"));
            Assert.Equal("DRIVER_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("DRI-2"))).Code);
            service.Retire("DRI-1");
            service.Save(Sample("DRI-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
