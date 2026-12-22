using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires routes.</summary>
    public sealed class RouteService
    {
        readonly RouteRepository _items;
        readonly IdGenerator _ids;

        public RouteService(RouteRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("ROU");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Route route)
        {
            var problems = RouteValidator.Check(route);
            if (problems.Count > 0) throw new DomainException("ROUTE_INVALID", string.Join(" ", problems));
            if (_items.FindByCode(route.Code) is { } other && other.Id != route.Id && other.Active)
            {
                throw new DomainException("ROUTE_EXISTS", $"{other.Id} already has the code {route.Code}.");
            }

            _items.Save(route);
        }

        public void Retire(string id)
        {
            var route = _items.Get(id);
            if (!route.Active) throw new DomainException("ROUTE_RETIRED", $"{route.Id} is already retired.");
            route.Active = false;
            _items.Save(route);
        }

        public void Restore(string id)
        {
            var route = _items.Get(id);
            route.Active = true;
            Save(route);
        }

        public string Export()
        {
            var writer = new StringWriter();
            RouteCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = RouteCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => RouteValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("ROUTE_IMPORT", string.Join("\n", wrong));
            foreach (var route in read) Save(route);
            return read.Count;
        }
    }
}
