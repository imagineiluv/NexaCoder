using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>Reads and writes comma separated values with quotes, as Excel does.</summary>
    public static class Csv
    {
        public static string Line(IEnumerable<string> values) => string.Join(",", values.Select(Quote));

        static string Quote(string value) =>
            value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";

        public static List<string> Parse(string line)
        {
            var values = new List<string>();
            var current = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c != '"') current.Append(c);
                    else if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                    else quoted = false;
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { values.Add(current.ToString()); current.Clear(); }
                else current.Append(c);
            }

            values.Add(current.ToString());
            return values;
        }

        /// <summary>The rows under a header, each as a lookup by column name.</summary>
        public static IEnumerable<CsvRow> Rows(TextReader reader)
        {
            if (reader.ReadLine() is not { } first) yield break;
            var header = Parse(first);
            int number = 1;
            while (reader.ReadLine() is { } line)
            {
                number++;
                if (line.Length > 0) yield return new CsvRow(number, header, Parse(line));
            }
        }

        public static string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);
        public static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
        public static string Text(bool value) => value ? "Y" : "N";
        public static string Text(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public sealed class CsvRow
    {
        readonly IReadOnlyList<string> _header;
        readonly IReadOnlyList<string> _values;

        public CsvRow(int number, IReadOnlyList<string> header, IReadOnlyList<string> values)
        {
            Number = number;
            _header = header;
            _values = values;
        }

        public int Number { get; }

        public string Text(string column)
        {
            for (int i = 0; i < _header.Count && i < _values.Count; i++)
            {
                if (_header[i].Equals(column, StringComparison.OrdinalIgnoreCase)) return _values[i].Trim();
            }

            return "";
        }

        public decimal Amount(string column) =>
            decimal.TryParse(Text(column), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : throw Bad(column, "a number");

        public int Whole(string column) =>
            int.TryParse(Text(column), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : throw Bad(column, "a whole number");

        public bool Flag(string column) => Text(column).Equals("Y", StringComparison.OrdinalIgnoreCase);

        public DateTime Date(string column) =>
            DateTime.TryParseExact(Text(column), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : throw Bad(column, "a date (yyyy-MM-dd)");

        DomainException Bad(string column, string expected) => new("CSV_VALUE", $"Row {Number}: {column} is not {expected}: '{Text(column)}'");
    }
}
