using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class VehicleTests
    {
        static Vehicle Sample(string id) => new(id) { Plate = "Plate one", LoadKilos = 10, Pallets = 0, InspectionFrom = new DateTime(2026, 1, 5), InspectionUntil = new DateTime(2026, 12, 31), Electric = true };

        static VehicleService Service(out VehicleRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new VehicleRepository(clock);
            return new VehicleService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Plate_is_checked_1()
        {
            var vehicle = Sample("VEH-1");
            vehicle.Plate = "";
            Assert.Contains("Plate is needed.", VehicleValidator.Check(vehicle));
        }

        [Fact]
        public void Plate_is_checked_2()
        {
            var vehicle = Sample("VEH-1");
            vehicle.Plate = new string('x', 13);
            Assert.Contains("Plate has at most 12 characters.", VehicleValidator.Check(vehicle));
        }

        [Fact]
        public void LoadKilos_is_checked_3()
        {
            var vehicle = Sample("VEH-1");
            vehicle.LoadKilos = 0;
            Assert.Contains("Load kilos must be more than zero.", VehicleValidator.Check(vehicle));
        }

        [Fact]
        public void Pallets_is_checked_4()
        {
            var vehicle = Sample("VEH-1");
            vehicle.Pallets = 41;
            Assert.Contains("Pallets must be between 0 and 40.", VehicleValidator.Check(vehicle));
        }

        [Fact]
        public void InspectionUntil_is_checked_5()
        {
            var vehicle = Sample("VEH-1");
            vehicle.InspectionUntil = new DateTime(2025, 1, 1);
            Assert.Contains("Inspection until cannot be before inspectionfrom.", VehicleValidator.Check(vehicle));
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
            service.Save(Sample("VEH-1"));
            Assert.Equal("VEHICLE_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("VEH-2"))).Code);
            service.Retire("VEH-1");
            service.Save(Sample("VEH-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
