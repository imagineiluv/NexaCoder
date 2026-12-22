using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Orders;

namespace Depot.App
{
    /// <summary>The commands of the console, one line each: "order C1 card P1=2 P2=1".</summary>
    public sealed class Commands
    {
        readonly DepotHost _host;
        readonly TextWriter _output;

        public Commands(DepotHost host, TextWriter output)
        {
            _host = host;
            _output = output;
        }

        /// <summary>False when the program should end.</summary>
        public bool Run(string line)
        {
            var words = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return true;
            try
            {
                switch (words[0].ToLowerInvariant())
                {
                    case "order": Order(words); break;
                    case "cancel": _host.Orders.Cancel(Word(words, 1), string.Join(" ", words.Skip(2))); _output.WriteLine("Cancelled."); break;
                    case "receive": _host.Ledger.Receive(Word(words, 1), Number(words, 2), "delivery"); _output.WriteLine("Received."); break;
                    case "ship": _output.WriteLine($"Shipped: {string.Join(", ", _host.Shipments.ShipPaid())}"); break;
                    case "return": Return(words); break;
                    case "stock": _output.Write(_host.Stock.Text()); break;
                    case "sales": _output.Write(_host.Sales.Text(_host.Clock.Now.Date.AddDays(-30), _host.Clock.Now.Date)); break;
                    case "statement": _output.Write(_host.Statements.Text(Word(words, 1))); break;
                    case "grades": _output.WriteLine($"Changed: {string.Join(", ", _host.Grades.Run())}"); break;
                    case "quit": return false;
                    default: _output.WriteLine($"Unknown command: {words[0]}"); break;
                }
            }
            catch (DomainException ex)
            {
                _output.WriteLine($"{ex.Code}: {ex.Message}");
            }

            return true;
        }

        void Order(IReadOnlyList<string> words)
        {
            if (!Enum.TryParse<PaymentMethod>(Word(words, 2), ignoreCase: true, out var method)) throw new DomainException("USAGE", "Pay with card, transfer or credit.");
            var lines = words.Skip(3).Select(w => w.Split('=')).Select(p => new OrderRequestLine(p[0], p.Length > 1 && int.TryParse(p[1], out var n) ? n : 1)).ToList();
            var order = _host.Orders.Place(Word(words, 1), lines, method);
            _output.WriteLine($"{order.Id}: {order.Status}");
        }

        void Return(IReadOnlyList<string> words)
        {
            var receipt = _host.Returns.Accept(Word(words, 1), Word(words, 2), Number(words, 3), damaged: words.Contains("damaged"));
            _output.WriteLine($"Refund: {receipt.Refund:N0} won");
        }

        static string Word(IReadOnlyList<string> words, int index) => index < words.Count ? words[index] : throw new DomainException("USAGE", $"Word {index + 1} is missing.");

        static int Number(IReadOnlyList<string> words, int index) => int.TryParse(Word(words, index), out var n) ? n : throw new DomainException("USAGE", $"Not a number: {words[index]}");
    }
}
