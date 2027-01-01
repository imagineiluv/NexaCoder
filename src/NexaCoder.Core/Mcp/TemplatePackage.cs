using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace NexaCoder.Core.Mcp
{
    public static class TemplatePackage
    {
        const string Schema = "nexa-process-library/1", Runner = "testbench.label.tcp";
        static string Known(JsonNode row)
        {
            var id = (string?)row["template"];
            if (id is not ("printer" or "combined" or "cognex") || (string?)row["version"] != "1.0.0")
                throw new InvalidDataException($"Unsupported template {id} v{row["version"]}. This client supports label templates v1.0.0.");
            return id;
        }

        static JsonArray References(JsonNode package)
        {
            if ((string?)package["schema"] != Schema || (string?)package["runner"] != Runner ||
                package.AsObject().Count != 3 || package["templates"] is not JsonArray refs || refs.Count is < 1 or > 16)
                throw new InvalidDataException("Invalid process package or incompatible runner.");
            foreach (var entry in refs)
            {
                if (entry is not JsonObject row || row.Count != 2) throw new InvalidDataException("Expected only template and version.");
                Known(row);
            }
            return refs;
        }

        public static string Export(string request, JsonNode preview)
        {
            if ((bool?)preview["saved"] != false || (bool?)preview["executed"] != false)
                throw new InvalidDataException("Expected a read-only preview.");
            var refs = References(preview["package"]!);
            var input = JsonNode.Parse(request)!.AsArray();
            if (input.Count != refs.Count) throw new InvalidDataException("Incomplete preview.");
            var clean = new JsonArray();
            for (int i=0; i<input.Count; i++)
            {
                var row = input[i]!;
                if ((string?)row["runner"] != Runner || Known(row) != Known(refs[i]!))
                    throw new InvalidDataException("Template preview differs from draft.");
                clean.Add(new JsonObject { ["template"]=Known(row), ["version"]="1.0.0" });
            }
            return new JsonObject { ["schema"]=Schema, ["runner"]=Runner, ["templates"]=clean }
                .ToJsonString(new JsonSerializerOptions { WriteIndented=true });
        }

        public static JsonObject NewBinding(JsonArray rows, JsonNode template)
        {
            if (rows.Count >= 16) throw new InvalidDataException("Maximum 16 profiles.");
            bool Used(string key, string value) => rows.Any(r =>
                string.Equals(r![key]?.ToString(),value,StringComparison.OrdinalIgnoreCase));
            for (int i=1;i<=128;i++)
            {
                if (Used("name","Cell"+i) || Used("tag","Ready"+i) || Used("address","M"+i)) continue;
                var row = new JsonObject { ["template"]=template["id"]!.DeepClone(), ["version"]=template["version"]!.DeepClone(),
                    ["runner"]=template["runner"]!.DeepClone(), ["name"]="Cell"+i, ["tag"]="Ready"+i, ["address"]="M"+i };
                if ((string?)template["id"]!="printer") row["readerPort"]=10300+i;
                if ((string?)template["id"]!="cognex") row["printerPort"]=9100+i;
                if (new[]{"readerPort","printerPort"}.Any(key => row[key] is JsonNode port &&
                    (Used("readerPort",port.ToString()) || Used("printerPort",port.ToString())))) continue;
                return row;
            }
            throw new InvalidDataException("No available device binding.");
        }
        public static JsonArray Append(string request, string package, JsonArray catalog)
        {
            if (package.Length > 65536) throw new InvalidDataException("Package exceeds 64 KiB.");
            var refs = References(JsonNode.Parse(package)!);
            var rows = JsonNode.Parse(request)!.AsArray();
            if (rows.Count + refs.Count > 16) throw new InvalidDataException("Maximum 16 profiles.");
            foreach (var item in refs)
            {
                var id = Known(item!);
                if (!catalog.Any(t => (string?)t!["id"] == id && (string?)t["version"] == "1.0.0" && (string?)t["runner"] == Runner))
                    throw new InvalidDataException($"Missing {id} v1.0.0 on the connected TestBench server.");
                var row = NewBinding(rows, catalog.First(t => (string?)t!["id"] == id && (string?)t["version"] == "1.0.0" && (string?)t["runner"] == Runner)!);
                rows.Add(row);
            }
            return rows;
        }
    }
}
