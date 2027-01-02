using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UglyToad.PdfPig;

namespace NexaCoder.Tools.Excel
{
    public sealed record DocumentFragment(string Kind,string Location,string Text,string Status,string? Formula=null);
    public sealed record DocumentEvidenceResult(string Schema,string Source,string SourceSha256,IReadOnlyList<DocumentFragment> Fragments,bool Complete);

    /// <summary>Protocol-neutral, bounded evidence only. No field mapping, formula evaluation,
    /// OCR, command interpretation, or remote transmission occurs here.</summary>
    public static class DocumentEvidence
    {
        public const string Schema="nexa-document-evidence/1";
        const int MaxBytes=4*1024*1024, MaxFragments=4000, MaxText=128*1024, MaxFragmentText=4096;
        public static DocumentEvidenceResult Read(string name,Stream input,CancellationToken token)
        {
            if(string.IsNullOrWhiteSpace(name)||name!=Path.GetFileName(name)||name.Length>240||name.Any(char.IsControl))throw new ArgumentException("Expected a source file name, not a path.");
            using var snapshot=new MemoryStream();
            var buffer=new byte[8192];int n;
            while((n=input.Read(buffer,0,buffer.Length))!=0)
            {
                token.ThrowIfCancellationRequested();if(snapshot.Length+n>MaxBytes)throw new InvalidDataException("Document exceeds 4 MiB.");snapshot.Write(buffer,0,n);
            }
            using var sha=SHA256.Create();
            string hash=BitConverter.ToString(sha.ComputeHash(snapshot.ToArray())).Replace("-","").ToLowerInvariant();
            snapshot.Position=0;
            var fragments=new List<DocumentFragment>();bool complete=true,limit=false;int total=0;
            void Add(string kind,string location,string? text,string status="readable",string? formula=null)
            {
                token.ThrowIfCancellationRequested();if(limit)return;
                text??="";
                if(location.Length>512||location.Any(char.IsControl))throw new InvalidDataException("Unsupported source location.");
                if(text.Length>MaxFragmentText||(formula?.Length??0)>MaxFragmentText){text="";formula=null;status="fragment-limit";}
                int size=text.Length+(formula?.Length??0)+location.Length;
                if(fragments.Count>=MaxFragments-1||total+size>MaxText)
                {fragments.Add(new("diagnostic",location,"","document-limit"));complete=false;limit=true;return;}
                total+=size;if(status!="readable")complete=false;
                fragments.Add(new(kind,location,text,status,formula));
            }
            switch(Path.GetExtension(name).ToLowerInvariant())
            {
                case ".txt": case ".md": case ".tsv":
                    using(var reader=new StreamReader(snapshot,new UTF8Encoding(false,true),true))
                    {
                        int line=0;while(!limit&&reader.ReadLine() is string text)
                        {token.ThrowIfCancellationRequested();line++;if(!string.IsNullOrWhiteSpace(text))Add("line","line "+line,text);}
                    }
                    break;
                case ".xlsx":
                    using(var book=Workbook.Open(snapshot))
                    {
                        if(book.Sheets.Count>16)throw new InvalidDataException("Select up to 16 sheets.");
                        foreach(var sheet in book.Sheets)
                        {
                            token.ThrowIfCancellationRequested();if(limit)break;
                            if(sheet.Hidden){Add("sheet",sheet.Name,"","hidden-sheet");continue;}
                            if(!sheet.HasCells){Add("sheet",sheet.Name,"","non-cell-sheet");continue;}
                            var cells=book.Read(sheet,1,401,1,16384,401,token);
                            if(cells.LastRow>400||cells.EndRow<Math.Min(cells.LastRow,401))Add("sheet",sheet.Name,"","sheet-limit");
                            foreach(var region in cells.Merged)Add("range",sheet.Name+"!"+region,"","merged-range");
                            foreach(var cell in cells.Cells.Where(c=>c.Row<=400).OrderBy(c=>c.Row).ThenBy(c=>c.Column))
                            {
                                string location=sheet.Name+"!"+Workbook.ColumnName(cell.Column)+cell.Row;
                                string status=cell.Type=="e"?"cell-error":cell.Formula!=null||cell.Shared!=null?"formula-unverified":"readable";
                                Add("cell",location,cell.Text,status,cell.Formula);
                            }
                        }
                    }
                    break;
                case ".pdf":
                    using(var pdf=PdfDocument.Open(snapshot,new ParsingOptions{UseLenientParsing=false}))
                    {
                        if(pdf.NumberOfPages is <1 or >64)throw new InvalidDataException("Select up to 64 PDF pages.");
                        for(int i=1;i<=pdf.NumberOfPages&&!limit;i++)
                        {
                            token.ThrowIfCancellationRequested();string location="p."+i;var page=pdf.GetPage(i);
                            if(page.Letters.All(l=>string.IsNullOrWhiteSpace(l.Value)))
                            {Add("page",location,"",page.NumberOfImages>0?"image-only":"no-readable-text");continue;}
                            try
                            {
                                int row=0;
                                foreach(var line in PdfTextLayout.PageLines(page,location))Add("line",location+" row "+(++row),line);
                                if(page.NumberOfImages>0)Add("page",location,"","image-review");
                            }
                            catch(InvalidDataException){Add("page",location,"","unreadable-page");}
                        }
                    }
                    break;
                default:throw new InvalidDataException("Select .xlsx, .pdf, .txt, .tsv or .md.");
            }
            if(fragments.Count==0)Add("document",name,"","no-readable-text");
            return new DocumentEvidenceResult(Schema,name,hash,Array.AsReadOnly(fragments.ToArray()),complete);
        }
    }
}
