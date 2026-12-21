using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires shelfs.</summary>
    public sealed class ShelfService
    {
        readonly ShelfRepository _items;
        readonly IdGenerator _ids;

        public ShelfService(ShelfRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("SHE");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Shelf shelf)
        {
            var problems = ShelfValidator.Check(shelf);
            if (problems.Count > 0) throw new DomainException("SHELF_INVALID", string.Join(" ", problems));
            if (_items.FindByCode(shelf.Code) is { } other && other.Id != shelf.Id && other.Active)
            {
                throw new DomainException("SHELF_EXISTS", $"{other.Id} already has the code {shelf.Code}.");
            }

            _items.Save(shelf);
        }

        public void Retire(string id)
        {
            var shelf = _items.Get(id);
            if (!shelf.Active) throw new DomainException("SHELF_RETIRED", $"{shelf.Id} is already retired.");
            shelf.Active = false;
            _items.Save(shelf);
        }

        public void Restore(string id)
        {
            var shelf = _items.Get(id);
            shelf.Active = true;
            Save(shelf);
        }

        public string Export()
        {
            var writer = new StringWriter();
            ShelfCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = ShelfCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => ShelfValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("SHELF_IMPORT", string.Join("\n", wrong));
            foreach (var shelf in read) Save(shelf);
            return read.Count;
        }
    }
}
