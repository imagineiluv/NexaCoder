using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace NexaCoder.Tools.Excel
{
    public static class SignalTable
    {
        public const string Header = "device signal address width type unit protocol role port relation value";
        public static IEnumerable<Dictionary<string,string>> Extract(string name,Stream input,CancellationToken token)
        {
            if (Path.GetExtension(name).Equals(".pdf",StringComparison.OrdinalIgnoreCase))
            {
                foreach (var row in PdfSignalTable.Extract(name,input,token)) yield return row;
                yield break;
            }
            using var book = Workbook.Open(input);
            var columns = Header.Split(' ');
            var sheets = book.Sheets.Where(s => s.HasCells && !s.Hidden).ToArray();
            if (sheets.Length == 0 || sheets.Length > 16) throw new InvalidDataException("Expected 1–16 visible worksheets.");
            foreach (var sheet in sheets)
            {
                var data = book.Read(sheet,1,130,1,12,130,token);
                if (data.LastRow > 129 || data.EndRow < data.LastRow || data.Merged.Count != 0 ||
                    data.Cells.Any(c => c.Formula != null || c.Column > 11 || c.Type == "e"))
                    throw new InvalidDataException(sheet.Name+" • review formulas, errors, merged cells or extra rows and columns.");
                var cells = data.Cells.ToDictionary(c => (c.Row,c.Column),c => c.Text ?? "");
                for (int r=1;r<=data.LastRow;r++)
                {
                    var fields = new Dictionary<string,string>();
                    for (int i=0;i<columns.Length;i++)
                        fields[columns[i]] = cells.TryGetValue((r,i+1),out var text) ? text : "";
                    if (r == 1)
                    {
                        if (columns.Any(k => fields[k]!=k)) throw new InvalidDataException(sheet.Name+" • expected A1:K1 "+Header);
                        continue;
                    }
                    if (fields.Values.All(string.IsNullOrEmpty)) continue;
                    fields["raw"] = string.Join(" | ",columns.Select(k => fields[k]));
                    fields["source"] = name;
                    fields["location"] = $"{sheet.Name}!A{r}:K{r}";
                    yield return fields;
                }
            }
        }
    }
}
