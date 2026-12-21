using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class CostCenterTests
    {
        static CostCenter Sample(string id) => new(id) { Code = "AB-12", Name = "Name one", ManagerId = "ManagerId one", YearBudget = 1, Closed = true };

        static CostCenterService Service(out CostCenterRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new CostCenterRepository(clock);
            return new CostCenterService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Code_is_checked_1()
        {
            var costCenter = Sample("COS-1");
            costCenter.Code = "12-AB";
            Assert.Contains("Code must look like AB-12.", CostCenterValidator.Check(costCenter));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var costCenter = Sample("COS-1");
            costCenter.Name = "";
            Assert.Contains("Name is needed.", CostCenterValidator.Check(costCenter));
        }

        [Fact]
        public void Name_is_checked_3()
        {
            var costCenter = Sample("COS-1");
            costCenter.Name = new string('x', 61);
            Assert.Contains("Name has at most 60 characters.", CostCenterValidator.Check(costCenter));
        }

        [Fact]
        public void ManagerId_is_checked_4()
        {
            var costCenter = Sample("COS-1");
            costCenter.ManagerId = "";
            Assert.Contains("Manager id is needed.", CostCenterValidator.Check(costCenter));
        }

        [Fact]
        public void YearBudget_is_checked_5()
        {
            var costCenter = Sample("COS-1");
            costCenter.YearBudget = -1;
            Assert.Contains("Year budget must be at least 0.", CostCenterValidator.Check(costCenter));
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
            service.Save(Sample("COS-1"));
            Assert.Equal("COSTCENTER_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("COS-2"))).Code);
            service.Retire("COS-1");
            service.Save(Sample("COS-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
