using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Core.Files
{
    // Retain the entire document, including opaque equipment extensions.
    public sealed class WorkflowGraph
    {
        public sealed record Vertex(string Id, string Caption, string Json);
        public sealed record Link(string From, string To, string Caption, string Json);
        static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        public string Text { get; }
        public IReadOnlyList<Vertex> Nodes { get; }
        public IReadOnlyList<Link> Edges { get; }
        public IReadOnlyList<string> Errors { get; }
        public bool Sequence { get; }
        public int Scenario { get; }
        public string ScenarioId => Sequence ? Field(root["scenarios"]![Scenario],"id") : "";
        public IEnumerable<string> Modes => root["modes"] is JsonArray modes
            ? modes.Select(m => Field(m,"id")) : Enumerable.Empty<string>();
        public IReadOnlyList<string> Scenarios { get; }
        readonly JsonObject root;
        readonly JsonArray nodes;
        readonly JsonArray? edges;

        static string Field(JsonNode? o, string key) => o?[key]?.GetValue<string>() ?? "";
        static JsonArray ArrayOf(JsonNode? n) => n as JsonArray ?? throw new InvalidDataException("Expected a JSON array.");
        static JsonObject ObjectOf(JsonNode? n) => n as JsonObject ?? throw new InvalidDataException("Expected a JSON object.");

        public sealed record DeviceLink(int Index,string Id,string Client,string Server,string Protocol,int Port);

        public IEnumerable<DeviceLink> LocalDevices()
        {
            if (!Sequence || root["links"] is not JsonArray links) yield break;
            const string prefix="127.0.0.1:";
            for (int i=0;i<links.Count;i++)
            {
                var link=ObjectOf(links[i]);
                if (link["address"] is not JsonValue address || !address.TryGetValue<string>(out var text) ||
                    !text.StartsWith(prefix,StringComparison.Ordinal) || link["via"]!=null ||
                    !int.TryParse(text.Substring(prefix.Length),System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,out int port)) continue;
                var kind=Field(link,"kind");
                if (kind is "tcp" or "hsms" or "mc3e")
                    yield return new DeviceLink(i,Field(link,"id"),Field(link,"client"),Field(link,"server"),kind,port);
            }
        }

        public WorkflowGraph ConfigureDevices(IEnumerable<DeviceLink> changes)
        {
            var copy=root.DeepClone();
            var available=LocalDevices().ToDictionary(x=>x.Index);
            bool changed=false;
            foreach (var item in changes)
            {
                if (!available.TryGetValue(item.Index,out var old) || item.Id!=old.Id ||
                    item.Protocol is not ("tcp" or "mc3e" or "hsms") || item.Port is <1 or >65535 ||
                    !((item.Client==old.Client && item.Server==old.Server) || (item.Client==old.Server && item.Server==old.Client)))
                    throw new InvalidOperationException("Invalid local device settings for "+item.Id);
                available.Remove(item.Index);
                if (item==old) continue;
                var link=copy["links"]![item.Index]!;
                link["client"]=item.Client;
                link["server"]=item.Server;
                link["kind"]=item.Protocol;
                link["address"]="127.0.0.1:"+item.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                changed=true;
            }
            return changed ? new WorkflowGraph(copy.ToJsonString(Pretty),Scenario) : this;
        }

        public sealed record MissingTag(string FieldName,int Slot,string Name)
        {
            public override string ToString() => (Slot < 0 ? "sig" : $"see.{FieldName}[{Slot}]") + " → " + Name;
        }

        public string AddressOf(string tag) => root["signals"]?[tag]?.GetValue<string>() ??
            throw new InvalidOperationException("Unknown signal.");

        internal WorkflowGraph ChangeAddress(string tag,string before,string after)
        {
            if (!Sequence || AddressOf(tag) != before || string.IsNullOrWhiteSpace(after) ||
                TagNames.Any(name => name != tag && string.Equals(AddressOf(name),after,StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Signal changed or address already assigned.");
            var copy = root.DeepClone();
            copy["signals"]![tag] = after;
            return new WorkflowGraph(copy.ToJsonString(Pretty),Scenario);
        }
        public IEnumerable<string> TagNames => root["signals"] is JsonObject tags
            ? tags.Select(p => p.Key) : Enumerable.Empty<string>();

        public IEnumerable<MissingTag> MissingTags(int index)
        {
            if (!Sequence) yield break;
            var step = nodes[index]!;
            bool Unknown(string name) => root["signals"] is not JsonObject map || !map.ContainsKey(name);
            if (step["sig"] is JsonValue signal && signal.TryGetValue<string>(out var name) && Unknown(name))
                yield return new MissingTag("sig",-1,name);
            if (step["see"] is JsonObject see)
                foreach (var field in new[]{"on","off","read"})
                    if (see[field] is JsonArray list)
                        for (int i = 0; i < list.Count; i++)
                            if (list[i] is JsonValue entry && entry.TryGetValue<string>(out var tag) && Unknown(tag))
                                yield return new MissingTag(field,i,tag);
        }

        public string[] TagCandidates(int index,MissingTag missing)
        {
            if (!MissingTags(index).Contains(missing))
                throw new InvalidOperationException("Select an unresolved reference.");
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (missing.Slot >= 0 && nodes[index]!["see"] is JsonObject see)
                foreach (var field in new[]{"on","off","read"})
                    if (see[field] is JsonArray list)
                        foreach (var entry in list)
                            if (entry is JsonValue value && value.TryGetValue<string>(out var name)) used.Add(name);
            return TagNames.Where(n => !used.Contains(n)).ToArray();
        }

        public string RepairTag(int index,MissingTag missing,string replacement)
        {
            if (!TagCandidates(index,missing).Contains(replacement))
                throw new InvalidOperationException("Select an unused declared tag.");
            var step = nodes[index]!.DeepClone();
            if (missing.Slot < 0) step["sig"] = replacement;
            else step["see"]![missing.FieldName]![missing.Slot] = replacement;
            return step.ToJsonString(Pretty);
        }

        public WorkflowGraph(string text, int scenario = 0)
        {
            Text = text;
            root = ObjectOf(JsonNode.Parse(text));
            Scenario = scenario;
            Sequence = Field(root, "schema") == "nexa-scenario/0.1";
            var scenarios = Sequence ? ArrayOf(root["scenarios"]) : new JsonArray();
            Scenarios = scenarios.Select(s => Field(s,"id") + "  " + Field(s,"name")).ToList();
            if (Sequence)
            {
                if (scenario < 0 || scenario >= scenarios.Count) throw new InvalidDataException("No scenario to display.");
                nodes = ArrayOf(scenarios[scenario]?["steps"]);
            }
            else
            {
                var graph = ObjectOf(root["graph"] ?? root);
                nodes = ArrayOf(graph["nodes"]);
                edges = ArrayOf(graph["edges"]);
            }
            var errors = new List<string>();
            var vertices = new List<Vertex>();
            var links = new List<Link>();
            var ids = new HashSet<string>();
            var ports = new HashSet<(string,string,string)>();
            var declared = new HashSet<string>();
            foreach (var item in nodes)
            {
                var n = ObjectOf(item);
                var id = Sequence ? (vertices.Count + 1).ToString() : Field(n,"id");
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) errors.Add("Missing or duplicate node ID " + id);
                var caption = Field(n,"typeId");
                if (Sequence)
                {
                    foreach (var tag in MissingTags(vertices.Count)) errors.Add(id + " unknown tag " + tag);
                    var actor = Field(n,"at");
                    var route = actor.Length > 0 ? actor : Field(n,"from") + " → " + Field(n,"to");
                    caption = route + "  " + (n["msg"] ?? n["sig"] ?? n["label"] ?? n["text"]);
                    if (n["t"] is not JsonValue time || !time.TryGetValue<double>(out var seconds) || seconds < 0 || double.IsInfinity(seconds))
                        errors.Add(id + " invalid step time");
                    if (actor.Length == 0 && (Field(n,"from") == "" || Field(n,"to") == ""))
                        errors.Add(id + " missing step participants");
                    if (vertices.Count > 0) links.Add(new Link(vertices.Last().Id,id,"",""));
                }
                else
                {
                    if (caption == "") caption = Field(n,"type");
                    if (caption == "") errors.Add(id + " missing type");
                    if (n["ports"] != null)
                    {
                        declared.Add(id);
                        foreach (var p in ArrayOf(n["ports"]))
                        {
                            var direction = Field(p,"direction");
                            var port = Field(p,"id");
                            if (port == "" || (direction != "input" && direction != "output") || !ports.Add((id,port,direction)))
                                errors.Add(id + " invalid port " + port);
                        }
                    }
                }
                vertices.Add(new Vertex(id,caption,n.ToJsonString(Pretty)));
            }
            var edgeIds = new HashSet<string>();
            foreach (var item in edges ?? new JsonArray())
            {
                var e = ObjectOf(item);
                var key = Field(e,"id");
                if (key == "" || !edgeIds.Add(key)) errors.Add("Missing or duplicate edge ID " + key);
                string Endpoint(string side,string direction)
                {
                    var end = ObjectOf(e[side]);
                    var id = Field(end,"nodeId");
                    var port = Field(end,"portId");
                    if (!ids.Contains(id) || port == "" || (declared.Contains(id) && !ports.Contains((id,port,direction))))
                        errors.Add(id + " invalid " + direction + " " + port + " on " + key);
                    return id;
                }
                links.Add(new Link(Endpoint("from","output"),Endpoint("to","input"),
                    Field(e["from"],"portId") + " → " + Field(e["to"],"portId"), e.ToJsonString(Pretty)));
            }
            Nodes = vertices;
            Edges = links;
            Errors = errors;
        }

        // Edits run on a fresh snapshot. Invalid drafts remain inspectable and undoable.
        public WorkflowGraph Edit(bool edge, int index, string? json)
        {
            var copy = new WorkflowGraph(Text, Scenario);
            var array = edge ? copy.edges ?? throw new InvalidOperationException("Step order defines connections.") : copy.nodes;
            if (json != null)
            {
                var value = ObjectOf(JsonNode.Parse(json));
                if (index == -1) array.Add(value);
                else
                {
                    if (!Sequence && Field(array[index],"id") != Field(value,"id"))
                        throw new InvalidOperationException("Keep the existing ID to preserve references.");
                    array[index] = value;
                }
            }
            else
            {
                if (!Sequence)
                {
                    var id = Field(array[index],"id");
                    if (!edge)
                    {
                        for (int i = Edges.Count - 1; i >= 0; i--)
                            if (Edges[i].From == id || Edges[i].To == id) copy.RemoveEdge(i);
                        (copy.root["editor"]?["nodes"] as JsonObject)?.Remove(id);
                    }
                    else (copy.root["editor"]?["edges"] as JsonObject)?.Remove(id);
                }
                array.RemoveAt(index);
            }
            return new WorkflowGraph(copy.root.ToJsonString(Pretty),Scenario);
        }

        void RemoveEdge(int index)
        {
            (root["editor"]?["edges"] as JsonObject)?.Remove(Field(edges![index],"id"));
            edges!.RemoveAt(index);
        }
    }
}
