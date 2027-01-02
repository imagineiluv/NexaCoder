using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.Excel
{
    internal static class DocumentEvidenceView
    {
        static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
        internal static JsonArray Fragments(DocumentEvidenceResult evidence)
        {
            var result=new JsonArray();
            for(int i=0;i<evidence.Fragments.Count;i++)
            {
                var f=evidence.Fragments[i];var item=new JsonObject{["fragmentId"]="f-"+(i+1).ToString("D6",System.Globalization.CultureInfo.InvariantCulture),
                    ["kind"]=f.Kind,["location"]=f.Location,["text"]=f.Text,["status"]=f.Status};
                if(f.Formula!=null)item["formula"]=f.Formula;result.Add(item);
            }
            return result;
        }
        internal static DocumentEvidenceResult Capture(string path,CancellationToken token,long maxBytes=4*1024*1024)
        {
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(input.Length>maxBytes)throw new InvalidDataException("Document exceeds configured file size.");
            return DocumentEvidence.Read(Path.GetFileName(path),input,token);
        }
        internal static JsonObject Envelope(DocumentEvidenceResult evidence)=>new(){["schema"]=evidence.Schema,["source"]=evidence.Source,
            ["sourceSha256"]=evidence.SourceSha256,["complete"]=evidence.Complete,["fragments"]=Fragments(evidence)};
        internal static ToolResult Page(string path,ToolArgs args,int budget,CancellationToken token,long maxBytes)
        {
            try
            {
                int offset=args.GetInt("offset")??1,limit=args.GetInt("limit")??100;
                if(offset<1||limit is <1 or >1000)return ToolResult.Error("Invalid document evidence page range.");
                var expected=args.GetString("sourceRevision");if(offset>1&&expected==null)return ToolResult.Error("Continuation requires exact sourceRevision.");
                var evidence=Capture(path,token,maxBytes);
                if(expected!=null&&expected!=evidence.SourceSha256)return ToolResult.Error("Source changed; read from first page again.");
                var items=Fragments(evidence);if(offset>items.Count)return ToolResult.Error("Page offset exceeds document fragments.");
                var part=new JsonArray();
                var page=new JsonObject{["schema"]="nexa-document-evidence-page/1",["source"]=evidence.Source,["sourceSha256"]=evidence.SourceSha256,
                    ["complete"]=evidence.Complete,["offset"]=offset,["totalFragments"]=items.Count,["nextOffset"]=null,["fragments"]=part};
                int end=Math.Min(items.Count,offset-1+limit);string output="";
                for(int index=offset-1;index<end;index++)
                {
                    token.ThrowIfCancellationRequested();part.Add(items[index]!.DeepClone());page["nextOffset"]=index+1<items.Count?JsonValue.Create(index+2):null;
                    string candidate=page.ToJsonString(Json);
                    if(Encoding.UTF8.GetByteCount(candidate)>Math.Min(65536,budget))
                    {part.RemoveAt(part.Count-1);break;}
                    output=candidate;
                }
                return output.Length==0?ToolResult.Error("A single evidence fragment exceeds the current output budget."):ToolResult.Ok(output);
            }
            catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException or InvalidOperationException or FormatException)
            {return ToolResult.Error("Cannot extract this document evidence: "+e.Message);}
        }
    }
}
