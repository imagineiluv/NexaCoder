using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    public sealed class MapRelocation
    {
        public sealed record Reference(string File,string Flow,string Node,string Kind,bool Exact);
        public IReadOnlyList<Reference> References { get; }
        public string Summary { get; }
        public bool Applied { get; private set; }
        readonly string map;
        readonly string original;
        readonly string draft;
        readonly Dictionary<string,string> observed;
        readonly TextFileFormat format;
        readonly FileTracker tracker = new();
        readonly BackupStore backups;

        static string Head(string text,string block)
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(text),new System.Xml.XmlReaderSettings
                { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            string? result = null;
            while (reader.Read())
                if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.Name == "Block" && reader.GetAttribute("DeviceCode") != null &&
                    (reader.GetAttribute("Name") ?? reader.GetAttribute("Key")) == block)
                {
                    if (result != null) throw new InvalidDataException("Ambiguous MAP block.");
                    result = reader.GetAttribute("HeadDevice");
                }
            return result ?? throw new InvalidDataException("MAP block missing.");
        }

        static string Hash(string value) => BackupStore.HashBytes(Encoding.UTF8.GetBytes(value)).ToLowerInvariant();
        static string ReadHash(string path)
        {
            if (!PathUtil.IsSafePath(path) || new FileInfo(path).Length > 4194304) throw new IOException("Unsafe or oversized input.");
            return BackupStore.HashBytes(File.ReadAllBytes(path));
        }

        internal MapRelocation(string path,Dictionary<string,string> files,JsonNode report,string block,string backup)
        {
            map = path;
            observed = files;
            backups = new BackupStore(backup);
            var bytes = File.ReadAllBytes(path);
            var text = TextFile.Decode(bytes);
            original = text.Text;
            format = text.Format;
            if (BackupStore.HashBytes(bytes) != files[path] || !TextFile.Encoded(original,format).SequenceEqual(bytes))
                throw new IOException("MAP changed or has mixed line endings. Reopen a consistent revision.");
            var move = report["move"]!.AsObject();
            string Field(string name) => move[name]!.GetValue<string>();
            if (move["conflicts"] is not JsonArray conflicts || conflicts.Count != 0)
                throw new InvalidDataException("Address range overlaps • " + move["conflicts"]);
            if (Field("block") != block || Field("sourceRevision") != Hash(original) ||
                report["saved"]?.GetValue<bool>() != false || report["executed"]?.GetValue<bool>() != false)
                throw new InvalidDataException("MAP response does not match the selected source.");
            int offset = move["offset"]!.GetValue<int>();
            string old = Field("original"), replacement = Field("replacement");
            if (old.Length == 0 || offset < 0 || offset > original.Length-old.Length ||
                original.Substring(offset,old.Length) != old || replacement.Length == 0 ||
                replacement.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("Invalid MAP patch.");
            draft = original.Remove(offset,old.Length).Insert(offset,replacement);
            if (Head(original,block) != old || Head(draft,block) != replacement || Hash(draft) != Field("targetRevision")) throw new InvalidDataException("Target revision mismatch.");
            References = report["hits"]!.AsArray().Select(r => new Reference(r!["file"]!.GetValue<string>(),
                r["flow"]!.GetValue<string>(),r["node"]!.GetValue<string>(),r["kind"]!.GetValue<string>(),
                r["exact"]!.GetValue<bool>())).ToArray();
            Summary = $"{report["device"]} → {block}    {Field("before")} → {Field("after")}    {move["points"]} points\n" +
                $"Items • {string.Join(", ",move["items"]!.AsArray().Select(n => n!.ToString()))}\n" +
                "Only the selected MAP address changes. Review dynamic references and run the full suite for unselected files.";
        }

        public void Commit(bool undo)
        {
            if (Applied != undo) throw new InvalidOperationException("Preview again.");
            foreach (var file in observed)
                if (ReadHash(file.Key) != file.Value) throw new IOException("Source changed • " + file.Key);
            if (!TextFile.WriteIfUnchanged(map,undo ? original : draft,format,observed[map],backups,tracker))
                throw new IOException("MAP changed. Preview again.");
            observed[map] = tracker.RecordedHash(map)!;
            Applied = !undo;
        }

        public static async Task<MapRelocation> PreviewAsync(McpServerConnection server,string map,string config,
            string block,string destination,string[] workflows,string? expect,CancellationToken token)
        {
            const string tool = "tb_map_impact";
            int i = server.Options.Args.IndexOf("--root");
            if (server.Options.BuiltIn == null || server.Name != BuiltInMcpRegistry.TestBench ||
                server.Options.Url != null || i < 0 || i+1 >= server.Options.Args.Count || !server.IsConnected ||
                !server.Tools.Any(t => t.ReadOnlyHint && t.Name == tool))
                throw new InvalidOperationException("Connect an updated local TestBench MCP server.");
            string root = server.Options.Args[i+1];
            var observed = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            string Include(string path)
            {
                if (!PathUtil.IsUnder(root,path)) throw new IOException("Select files inside the MCP project.");
                observed.Add(path,ReadHash(path));
                return PathUtil.Relative(root,path);
            }
            var args = new JsonObject { ["map"]=Include(map),["settings"]=Include(config),["block"]=block,["address"]=destination };
            if (expect != null) args["expect"] = Include(expect);
            var list = new JsonArray();
            foreach (var file in workflows) list.Add(Include(file));
            args["workflows"] = list;
            var response = await server.CallAsync(tool,args,token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            return new MapRelocation(map,observed,JsonNode.Parse(response.Text)!,block,Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NexaCoder","GraphBackups",Guid.NewGuid().ToString("N")));
        }
    }
}
