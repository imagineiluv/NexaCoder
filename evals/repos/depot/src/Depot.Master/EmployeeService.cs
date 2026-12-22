using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires employees.</summary>
    public sealed class EmployeeService
    {
        readonly EmployeeRepository _items;
        readonly IdGenerator _ids;

        public EmployeeService(EmployeeRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("EMP");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Employee employee)
        {
            var problems = EmployeeValidator.Check(employee);
            if (problems.Count > 0) throw new DomainException("EMPLOYEE_INVALID", string.Join(" ", problems));
            if (_items.FindByName(employee.Name) is { } other && other.Id != employee.Id && other.Active)
            {
                throw new DomainException("EMPLOYEE_EXISTS", $"{other.Id} already has the name {employee.Name}.");
            }

            _items.Save(employee);
        }

        public void Retire(string id)
        {
            var employee = _items.Get(id);
            if (!employee.Active) throw new DomainException("EMPLOYEE_RETIRED", $"{employee.Id} is already retired.");
            employee.Active = false;
            _items.Save(employee);
        }

        public void Restore(string id)
        {
            var employee = _items.Get(id);
            employee.Active = true;
            Save(employee);
        }

        public string Export()
        {
            var writer = new StringWriter();
            EmployeeCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = EmployeeCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => EmployeeValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("EMPLOYEE_IMPORT", string.Join("\n", wrong));
            foreach (var employee in read) Save(employee);
            return read.Count;
        }
    }
}
