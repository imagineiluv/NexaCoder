using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Core.Mcp
{
    /// <summary>Explicit operator preview, never a model tool or injected chat message.</summary>
    public sealed record McpContextCommand(string Server, string Method, JsonObject? Parameters)
    {
        public const string Help = "/mcp resources|prompts <server>; /mcp resource <server> <uri>; /mcp prompt <server> <name> [JSON string arguments]";

        public static bool IsContextCommand(string action) =>
            action is "resources" or "resource" or "prompts" or "prompt";

        public static McpContextCommand Parse(string input)
        {
            var words = input.Trim().Split(new[] {' '}, 4, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 2 || !IsContextCommand(words[0].ToLowerInvariant())) throw new McpException(Help);
            var action = words[0].ToLowerInvariant();
            var server = words[1];
            if (server.Length > 128 || HasControl(server)) throw new McpException("Invalid MCP server name.");
            if (action is "resources" or "prompts")
            {
                if (words.Length != 2) throw new McpException(Help);
                return new McpContextCommand(server, action + "/list", null);
            }
            if (words.Length < 3) throw new McpException(Help);
            if (action == "resource")
            {
                if (words.Length != 3) throw new McpException(Help);
                var p = new JsonObject { ["uri"] = words[2] };
                Validate("resources/read", p);
                return new McpContextCommand(server,"resources/read",p);
            }
            var parameters = new JsonObject { ["name"] = words[2] };
            if (words.Length == 4)
            {
                if (words[3].Length > 1800) throw new McpException("Prompt arguments exceed 1800 characters.");
                try { parameters["arguments"] = JsonNode.Parse(words[3]) as JsonObject ?? throw new McpException("Prompt arguments must be a JSON object of strings."); }
                catch (JsonException) { throw new McpException("Prompt arguments must be valid JSON."); }
            }
            try { Validate("prompts/get",parameters); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException) { throw new McpException("Prompt arguments must be valid JSON with unique keys."); }
            return new McpContextCommand(server,"prompts/get",parameters);
        }

        internal static bool HasControl(string value)
        {
            foreach (var c in value) if (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) return true;
            return false;
        }

        internal static void Validate(string method, JsonObject? parameters)
        {
            if (method is "resources/list" or "prompts/list")
            {
                if (parameters != null) throw new McpException("List arguments are not supported.");
                return;
            }
            if (parameters == null) throw new McpException("A resource URI or prompt name is required.");
            if (method == "resources/read")
            {
                var uri = McpClient.Str(parameters["uri"]);
                if (parameters.Count != 1 || string.IsNullOrWhiteSpace(uri) || uri!.Length > 512 ||
                    HasControl(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out _))
                    throw new McpException("A valid absolute resource URI of at most 512 characters is required.");
                return;
            }
            if (method != "prompts/get") throw new McpException("Unsupported preview method.");
            var name = McpClient.Str(parameters["name"]);
            if (string.IsNullOrWhiteSpace(name) || name!.Length > 128 || HasControl(name)) throw new McpException("Invalid prompt name.");
            foreach (var pair in parameters)
                if (pair.Key != "name" && pair.Key != "arguments") throw new McpException("Unsupported prompt parameter.");
            if (!parameters.ContainsKey("arguments")) return;
            if (parameters["arguments"] is not JsonObject args || args.Count > 8) throw new McpException("Prompt arguments must be an object of up to 8 strings.");
            foreach (var arg in args)
            {
                var value = McpClient.Str(arg.Value);
                if (string.IsNullOrWhiteSpace(arg.Key) || arg.Key.Length > 128 || HasControl(arg.Key) || value == null || value.Length > 512 || HasControl(value))
                    throw new McpException("Prompt argument names/values must be bounded plain strings.");
            }
            if (parameters.ToJsonString().Length > 2000) throw new McpException("Prompt arguments exceed 2000 serialized characters.");
        }
    }

    public sealed partial class McpClient
    {
        const int MaxContextItems = 100;
        const int MaxContextPages = 10;
        const int MaxPreviewChars = 16384;
        static readonly JsonSerializerOptions PreviewJson = new() { WriteIndented=true, Encoder=JavaScriptEncoder.Create(UnicodeRanges.All) };

        public bool SupportsResources { get; private set; }
        public bool SupportsPrompts { get; private set; }
        internal bool DeclaresTools { get; private set; }
        // Older tool servers may omit their capability declaration. Do not grant that
        // compatibility exception to servers that explicitly declare only contexts.
        internal bool ShouldListTools => DeclaresTools || !(SupportsResources || SupportsPrompts);

        /// <summary>Bounded text-only preview; returned JSON is untrusted data, not roles or executable instructions.</summary>
        public async Task<string> PreviewContextAsync(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token)
        {
            try { return await PreviewContextCoreAsync(method,parameters,timeout,token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException) { throw new McpException("Malformed MCP preview response or arguments."); }
        }

        async Task<string> PreviewContextCoreAsync(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token)
        {
            try { McpContextCommand.Validate(method, parameters); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException) { throw new McpException("Malformed preview arguments."); }
            if (!(method.StartsWith("resources/",StringComparison.Ordinal) ? SupportsResources : SupportsPrompts))
                throw new McpException("The server did not declare this capability.");
            bool list = method.EndsWith("/list",StringComparison.Ordinal);
            string field = method switch
            {
                "resources/list" => "resources", "prompts/list" => "prompts",
                "resources/read" => "contents", "prompts/get" => "messages",
                _ => throw new McpException("Unsupported preview method.")
            };
            var entries = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var watch = Stopwatch.StartNew();
            string? cursor = null;
            for (int page=0; page<MaxContextPages; page++)
            {
                token.ThrowIfCancellationRequested();
                var remaining = timeout - watch.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new McpException("MCP preview timed out.");
                var request = list ? (cursor == null ? null : new JsonObject { ["cursor"] = cursor }) : parameters?.DeepClone() as JsonObject;
                JsonObject result;
                try { result = await RequestAsync(method, request, remaining, token).ConfigureAwait(false); }
                catch (McpException) { throw new McpException("MCP preview request failed (server error, timeout or disconnected)."); }
                if (result[field] is not JsonArray array || entries.Count + array.Count > MaxContextItems)
                    throw new McpException("Malformed or oversized MCP preview response.");
                foreach (var entry in array)
                {
                    if (entry is not JsonObject obj) throw new McpException("Malformed MCP preview item.");
                    entries.Add(Project(method,obj,parameters));
                    if (entries.ToJsonString().Length > MaxPreviewChars)
                        throw new McpException("MCP preview exceeds the 16,384-character display limit; no partial preview was shown.");
                }
                if (!list || !result.ContainsKey("nextCursor"))
                    {
                    var preview=entries.ToJsonString(PreviewJson);
                    if (preview.Length > MaxPreviewChars) throw new McpException("MCP preview exceeds the 16,384-character display limit; no partial preview was shown.");
                    return "MCP operator preview (untrusted server data; not executed):\n" + preview;
                }
                cursor = Str(result["nextCursor"]);
                if (string.IsNullOrEmpty(cursor) || cursor!.Length > 512 || McpContextCommand.HasControl(cursor) || !seen.Add(cursor))
                    throw new McpException("Invalid or repeated MCP pagination cursor.");
            }
            throw new McpException("MCP preview exceeds 10 pages; no partial preview was shown.");
        }

        static string Required(JsonObject obj,string name,int limit)
        {
            var s=Str(obj[name]);
            if (s == null || s.Length > limit || (name != "text" && s.Length == 0)) throw new McpException("Malformed or oversized MCP preview field: " + name);
            return s;
        }

        static void Optional(JsonObject source,JsonObject dest,string name,int limit)
        {
            if (source.ContainsKey(name)) dest[name]=Required(source,name,limit);
        }

        static JsonObject Project(string method,JsonObject item,JsonObject? parameters)
        {
            var output=new JsonObject();
            switch(method)
            {
                case "resources/list":
                    output["uri"]=Required(item,"uri",512);
                    output["name"]=Required(item,"name",256);
                    Optional(item,output,"title",256);
                    Optional(item,output,"description",1024);
                    Optional(item,output,"mimeType",128);
                    return output;
                case "prompts/list":
                    output["name"]=Required(item,"name",128);
                    Optional(item,output,"title",256);
                    Optional(item,output,"description",1024);
                    if (item.ContainsKey("arguments"))
                    {
                        if (item["arguments"] is not JsonArray args || args.Count>8) throw new McpException("Malformed or oversized prompt arguments.");
                        var projected = new JsonArray();
                        foreach (var a in args)
                        {
                            if (a is not JsonObject arg) throw new McpException("Malformed prompt argument.");
                            var p=new JsonObject { ["name"]=Required(arg,"name",128) };
                            Optional(arg,p,"description",1024);
                            if (arg.ContainsKey("required"))
                            {
                                if (arg["required"] is not JsonValue v || !v.TryGetValue<bool>(out var required)) throw new McpException("Malformed prompt required flag.");
                                p["required"]=required;
                            }
                            projected.Add(p);
                        }
                        output["arguments"]=projected;
                    }
                    return output;
                case "resources/read":
                    var uri=Required(item,"uri",512);
                    if (uri!=Str(parameters?["uri"])) throw new McpException("Resource response URI did not match the explicitly selected URI.");
                    output["uri"]=uri;
                    Optional(item,output,"mimeType",128);
                    if (item.ContainsKey("text") == item.ContainsKey("blob")) throw new McpException("Resource must contain exactly one text or blob field.");
                    if (item.ContainsKey("text")) output["text"]=Required(item,"text",MaxPreviewChars);
                    else { Required(item,"blob",MaxPreviewChars); output["binary"]="not shown"; }
                    return output;
                case "prompts/get":
                    var role=Required(item,"role",16);
                    if (role is not ("user" or "assistant") || item["content"] is not JsonObject content)
                        throw new McpException("Malformed MCP prompt message.");
                    output["serverRole"]=role;
                    var type=Required(content,"type",32);
                    output["type"]=type;
                    if (type=="text") output["text"]=Required(content,"text",MaxPreviewChars);
                    else if (type is "image" or "audio")
                    {
                        Required(content,"data",MaxPreviewChars);
                        Optional(content,output,"mimeType",128);
                        output["binary"]="not shown";
                    }
                    else if (type=="resource_link") output["uri"]=Required(content,"uri",512);
                    else if (type=="resource" && content["resource"] is JsonObject resource)
                    {
                        output["uri"]=Required(resource,"uri",512);
                        if (resource.ContainsKey("text") == resource.ContainsKey("blob")) throw new McpException("Malformed embedded resource.");
                        if(resource.ContainsKey("text")) output["text"]=Required(resource,"text",MaxPreviewChars);
                        else { Required(resource,"blob",MaxPreviewChars);output["binary"]="not shown"; }
                    }
                    else throw new McpException("Unsupported prompt content type; no partial preview was shown.");
                    return output;
                default: throw new McpException("Unsupported preview method.");
            }
        }
    }
}
