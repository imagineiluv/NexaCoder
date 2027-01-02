using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace NexaCoder.Tools.Excel
{
    internal static class PdfSignalTable
    {
        internal static IEnumerable<Dictionary<string,string>> Extract(string name,Stream input,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var pdf = PdfDocument.Open(input,new ParsingOptions { UseLenientParsing = false });
            if (pdf.NumberOfPages is <1 or >64) throw new InvalidDataException(name+" • expected 1–64 pages.");
            var columns = SignalTable.Header.Split(' ');
            for (int p=1;p<=pdf.NumberOfPages;p++)
            {
                token.ThrowIfCancellationRequested();
                var page = pdf.GetPage(p);
                string where = name+" • p."+p;
                int line = 0;
                foreach (var text in PdfTextLayout.PageLines(page,where))
                {
                    token.ThrowIfCancellationRequested();
                    line++;
                    var values = text.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
                    string location = $"p.{p} • row {line}";
                    if (line == 1 && values.SequenceEqual(columns)) continue;
                    if (line == 1 || values.Length != columns.Length || text.Length > 512)
                        throw new InvalidDataException(name+" • "+location+" • review the table. Expected "+SignalTable.Header);
                    var row = new Dictionary<string,string> { ["source"]=name,["location"]=location,["raw"]=text };
                    for (int i=0;i<columns.Length;i++) row.Add(columns[i],values[i]);
                    yield return row;
                }
                if (line < 2) throw new InvalidDataException(where+" • no data rows.");
            }
        }

    }
}
