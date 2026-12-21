using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class InspectionTests
    {
        static Inspection Sample(string id) => new(id) { Number = "Number one", Subject = "Subject one", Done = new DateTime(2026, 1, 5), NextDue = new DateTime(2026, 12, 31), Score = 0, Passed = true };

        static InspectionService Service(out InspectionRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new InspectionRepository(clock);
            return new InspectionService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Number_is_checked_1()
        {
            var inspection = Sample("INS-1");
            inspection.Number = "";
            Assert.Contains("Number is needed.", InspectionValidator.Check(inspection));
        }

        [Fact]
        public void Number_is_checked_2()
        {
            var inspection = Sample("INS-1");
            inspection.Number = new string('x', 31);
            Assert.Contains("Number has at most 30 characters.", InspectionValidator.Check(inspection));
        }

        [Fact]
        public void Subject_is_checked_3()
        {
            var inspection = Sample("INS-1");
            inspection.Subject = "";
            Assert.Contains("Subject is needed.", InspectionValidator.Check(inspection));
        }

        [Fact]
        public void Subject_is_checked_4()
        {
            var inspection = Sample("INS-1");
            inspection.Subject = new string('x', 81);
            Assert.Contains("Subject has at most 80 characters.", InspectionValidator.Check(inspection));
        }

        [Fact]
        public void NextDue_is_checked_5()
        {
            var inspection = Sample("INS-1");
            inspection.NextDue = new DateTime(2025, 1, 1);
            Assert.Contains("Next due cannot be before done.", InspectionValidator.Check(inspection));
        }

        [Fact]
        public void Score_is_checked_6()
        {
            var inspection = Sample("INS-1");
            inspection.Score = 101;
            Assert.Contains("Score must be between 0 and 100.", InspectionValidator.Check(inspection));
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
            service.Save(Sample("INS-1"));
            Assert.Equal("INSPECTION_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("INS-2"))).Code);
            service.Retire("INS-1");
            service.Save(Sample("INS-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
