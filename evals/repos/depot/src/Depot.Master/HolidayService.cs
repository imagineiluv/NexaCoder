using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires holidaies.</summary>
    public sealed class HolidayService
    {
        readonly HolidayRepository _items;
        readonly IdGenerator _ids;

        public HolidayService(HolidayRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("HOL");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Holiday holiday)
        {
            var problems = HolidayValidator.Check(holiday);
            if (problems.Count > 0) throw new DomainException("HOLIDAY_INVALID", string.Join(" ", problems));
            if (_items.FindByName(holiday.Name) is { } other && other.Id != holiday.Id && other.Active)
            {
                throw new DomainException("HOLIDAY_EXISTS", $"{other.Id} already has the name {holiday.Name}.");
            }

            _items.Save(holiday);
        }

        public void Retire(string id)
        {
            var holiday = _items.Get(id);
            if (!holiday.Active) throw new DomainException("HOLIDAY_RETIRED", $"{holiday.Id} is already retired.");
            holiday.Active = false;
            _items.Save(holiday);
        }

        public void Restore(string id)
        {
            var holiday = _items.Get(id);
            holiday.Active = true;
            Save(holiday);
        }

        public string Export()
        {
            var writer = new StringWriter();
            HolidayCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = HolidayCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => HolidayValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("HOLIDAY_IMPORT", string.Join("\n", wrong));
            foreach (var holiday in read) Save(holiday);
            return read.Count;
        }
    }
}
