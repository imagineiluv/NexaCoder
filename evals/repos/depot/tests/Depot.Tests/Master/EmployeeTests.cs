using System;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Xunit;

namespace Depot.Tests
{
    public class EmployeeTests
    {
        static Employee Sample(string id) => new(id) { Name = "Name one", Email = "team@depot.example", Shift = 1, HourlyWage = 10, FirstAid = true };

        static EmployeeService Service(out EmployeeRepository items)
        {
            var clock = new FixedClock(new DateTime(2026, 3, 2));
            items = new EmployeeRepository(clock);
            return new EmployeeService(items, new IdGenerator(clock));
        }

        [Fact]
        public void Name_is_checked_1()
        {
            var employee = Sample("EMP-1");
            employee.Name = "";
            Assert.Contains("Name is needed.", EmployeeValidator.Check(employee));
        }

        [Fact]
        public void Name_is_checked_2()
        {
            var employee = Sample("EMP-1");
            employee.Name = new string('x', 61);
            Assert.Contains("Name has at most 60 characters.", EmployeeValidator.Check(employee));
        }

        [Fact]
        public void Email_is_checked_3()
        {
            var employee = Sample("EMP-1");
            employee.Email = "nobody";
            Assert.Contains("Email is not an email address.", EmployeeValidator.Check(employee));
        }

        [Fact]
        public void Shift_is_checked_4()
        {
            var employee = Sample("EMP-1");
            employee.Shift = 4;
            Assert.Contains("Shift must be between 1 and 3.", EmployeeValidator.Check(employee));
        }

        [Fact]
        public void HourlyWage_is_checked_5()
        {
            var employee = Sample("EMP-1");
            employee.HourlyWage = 0;
            Assert.Contains("Hourly wage must be more than zero.", EmployeeValidator.Check(employee));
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
            service.Save(Sample("EMP-1"));
            Assert.Equal("EMPLOYEE_EXISTS", Assert.Throws<DomainException>(() => service.Save(Sample("EMP-2"))).Code);
            service.Retire("EMP-1");
            service.Save(Sample("EMP-2"));
            Assert.Equal(2, items.Count);
        }
    }
}
