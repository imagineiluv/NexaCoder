using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class EquipmentTests
    {
        static Equipment Sample(string id) => new(id) { Serial = "Serial one", Kind = "Kind one", Bought = new DateTime(2026, 1, 5), WarrantyUntil = new DateTime(2026, 12, 31), Price = 10, Rented = true };

        static EquipmentService Service(out EquipmentRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new EquipmentRepository(clock);
            return new EquipmentService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Serial_is_checked_1()
        {
            var equipment = Sample("EQU-1");
            equipment.Serial = "";
            Assert.Contains("Serial is needed.", EquipmentValidator.Check(equipment));
        }

        [Fact]
        public void Serial_is_checked_2()
        {
            var equipment = Sample("EQU-1");
            equipment.Serial = new string('x', 41);
            Assert.Contains("Serial has at most 40 characters.", EquipmentValidator.Check(equipment));
        }

        [Fact]
        public void Kind_is_checked_3()
        {
            var equipment = Sample("EQU-1");
            equipment.Kind = "";
            Assert.Contains("Kind is needed.", EquipmentValidator.Check(equipment));
        }

        [Fact]
        public void Kind_is_checked_4()
        {
            var equipment = Sample("EQU-1");
            equipment.Kind = new string('x', 31);
            Assert.Contains("Kind has at most 30 characters.", EquipmentValidator.Check(equipment));
        }

        [Fact]
        public void WarrantyUntil_is_checked_5()
        {
            var equipment = Sample("EQU-1");
            equipment.WarrantyUntil = new DateTime(2025, 1, 1);
            Assert.Contains("Warranty until cannot be before bought.", EquipmentValidator.Check(equipment));
        }

        [Fact]
        public void Price_is_checked_6()
        {
            var equipment = Sample("EQU-1");
            equipment.Price = 0;
            Assert.Contains("Price must be more than zero.", EquipmentValidator.Check(equipment));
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
            service.Save(Sample("EQU-1"));
            Assert.Equal("EQUIPMENT_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("EQU-2"))).Code);
            service.Retire("EQU-1");
            service.Save(Sample("EQU-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
