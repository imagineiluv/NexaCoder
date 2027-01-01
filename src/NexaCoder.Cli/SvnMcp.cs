using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Cli
{
    // A deliberately small stdio MCP server. No Node, listener, additional package or LLM.
    internal sealed class SvnMcp
    {
        const int MaxReply = 24000;
        const int MaxOutput = 4 * 1024 * 1024;
        const int TimeoutMs = 15000;
        readonly string _root, _exe;
        readonly string? _configDir;
        readonly bool _remote;
        static readonly Regex Revision = new(@"\A(BASE|HEAD|[0-9]{1,12})\z", RegexOptions.CultureInvariant);
        static readonly HashSet<string> Names = new(StringComparer.Ordinal) { "svn_status", "svn_diff", "svn_info", "svn_log", "svn_blame", "svn_cat" };
        static readonly UTF8Encoding Utf8 = new(false, true);

        SvnMcp(string root, string executable, string? configDir, bool remote)
        {
            if (!Path.IsPathRooted(root) || !Path.IsPathRooted(executable))
                throw new ArgumentException("--root and --svn-exe must be absolute paths.");
            _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _exe = Path.GetFullPath(executable);
            if (!Directory.Exists(_root) || !Directory.Exists(Path.Combine(_root, ".svn")))
                throw new ArgumentException("Root must be the existing SVN working-copy root (with .svn).");
            if (!File.Exists(_exe) || !Path.GetFileName(_exe).Equals("svn.exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--svn-exe must select a trusted existing svn.exe.");
            if (_exe.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Install svn.exe outside the working copy.");
            CheckNoReparse(_root);
            CheckNoReparse(Path.Combine(_root, ".svn"));
            CheckNoReparse(_exe);
            if (configDir is not null)
            {
                if (!Path.IsPathRooted(configDir) || !Directory.Exists(configDir))
                    throw new ArgumentException("--config-dir must be an existing absolute directory.");
                CheckNoReparse(configDir);
                _configDir = Path.GetFullPath(configDir);
                if (_configDir.Equals(_root, StringComparison.OrdinalIgnoreCase) || _configDir.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("SVN configuration must be outside the working copy.");
            }
            _remote = remote;
        }

        public static async Task<int> RunAsync(string[] args)
        {
            try
            {
                string? root = null, exe = null, config = null;
                bool remote = false;
                for (int i = 0; i < args.Length; i++)
                {
                    var option = args[i];
                    string Next() => ++i < args.Length ? args[i] : throw new ArgumentException(option + " needs a value.");
                    switch (option)
                    {
                        case "--root": root = Next(); break;
                        case "--svn-exe": exe = Next(); break;
                        case "--config-dir": config = Next(); break;
                        case "--allow-remote": remote = true; break;
                        default: throw new ArgumentException("Unknown SVN MCP option: " + option);
                    }
                }
                if (root is null) throw new ArgumentException("--root required");
                if (NexaCoder.Core.Config.NexaConfig.Load(root, appConfigPath: NexaCoder.Tools.Hosting.AppHost.AppConfigPath).RequireOsIsolation)
                { Console.Error.WriteLine(NexaCoder.Core.Permissions.PermissionEngine.IsolationUnavailableReason); return 2; }
                var server = new SvnMcp(root,
                    exe ?? throw new ArgumentException("--svn-exe required"), config, remote);
                using var reader = new StreamReader(Console.OpenStandardInput(), Utf8, false);
                using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                string? line;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (line.Length == 0) continue;
                    if (line.Length > 1024 * 1024) { Console.Error.WriteLine("SVN MCP request exceeds 1 MiB."); return 2; }
                    object? response;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        response = await server.Handle(doc.RootElement).ConfigureAwait(false);
                    }
                    catch (JsonException) { response = RpcError(null, -32700, "Invalid JSON"); }
                    if (response is not null)
                        await writer.WriteLineAsync(JsonSerializer.Serialize(response)).ConfigureAwait(false);
                }
                return 0;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine("SVN MCP: " + ex.Message);
                return 2;
            }
        }

        static object RpcError(object? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
        static object Result(object id, object result) => new { jsonrpc = "2.0", id, result };
        static object ToolResult(string text, bool error = false) => new { content = new[] { new { type = "text", text } }, isError = error };
        static string? StringArg(JsonElement o, string name)
        {
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var value)) return null;
            if (value.ValueKind != JsonValueKind.String) throw new ArgumentException(name + " must be a string.");
            return value.GetString();
        }
        static JsonElement Field(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
        async Task<object?> Handle(JsonElement req)
        {
            if (req.ValueKind != JsonValueKind.Object) return RpcError(null, -32600, "Invalid request");
            var rawId = Field(req, "id");
            if (rawId.ValueKind == JsonValueKind.Undefined) return null; // notifications never receive a reply
            if (rawId.ValueKind != JsonValueKind.String && rawId.ValueKind != JsonValueKind.Number) return RpcError(null, -32600, "Invalid id");
            object id = rawId.Clone();
            try
            {
                if (StringArg(req, "jsonrpc") != "2.0") return RpcError(id, -32600, "Invalid JSON-RPC version");
                var method = StringArg(req, "method");
                var p = Field(req, "params");
                switch (method)
                {
                    case "initialize":
                        var version = StringArg(p, "protocolVersion");
                        return Result(id, new { protocolVersion = McpClient.SupportedProtocolVersions.Contains(version ?? "") ? version : McpClient.LatestProtocolVersion,
                            capabilities = new { tools = new { listChanged = false } }, serverInfo = new { name = "nexa-svn-mcp", version = "0.1.0" } });
                    case "ping": return Result(id, new { });
                    case "tools/list": return Result(id, new { tools = ToolList() });
                    case "tools/call":
                        try { return Result(id, ToolResult(await Execute(StringArg(p, "name") ?? "", Field(p, "arguments")).ConfigureAwait(false))); }
                        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or XmlException or System.ComponentModel.Win32Exception)
                        { return Result(id, ToolResult("SVN operation rejected or failed: " + ex.Message, true)); }
                    default: return RpcError(id, -32601, "Method not supported");
                }
            }
            catch (ArgumentException ex) { return RpcError(id, -32602, ex.Message); }
        }

        object[] ToolList() => new[]
        {
            Tool("svn_status", "List local SVN changes. Sensitive paths and external working copies are omitted.", false, false),
            Tool("svn_diff", "Read local changes for one explicit file. Use svn_status first; no directory or historical diff.", true, false),
            Tool("svn_info", "Read working-copy revision and type; no remote lookup.", false, false),
            Tool("svn_log", "Read up to 30 recent commit messages. Requires explicit server --allow-remote.", false, true),
            Tool("svn_blame", "Read committed line attribution for one file. Requires --allow-remote.", true, true),
            Tool("svn_cat", "Read one file at BASE (local) or HEAD/revision (--allow-remote).", true, true),
        };
        static object Tool(string name, string description, bool file, bool remote)
        {
            var props = new Dictionary<string, object> { ["path"] = new { type = "string", description = "Path relative to working copy; no absolute paths." } };
            if (name == "svn_cat" || name == "svn_blame")
                props["revision"] = new { type = "string", description = "BASE (default), HEAD, or numeric revision" };
            if (name == "svn_cat" || name == "svn_diff" || name == "svn_blame")
                props["encoding"] = new { type = "string", @enum = new[] { "utf8", "cp949" }, description = "Output text encoding (default UTF-8 with CP949 fallback)" };
            return new { name, description, inputSchema = new { type = "object", properties = props, required = file ? new[] { "path" } : Array.Empty<string>(), additionalProperties = false },
                annotations = new { readOnlyHint = true, destructiveHint = false, openWorldHint = remote } };
        }

        static bool Denied(string segment)
        {
            var x = segment.ToLowerInvariant();
            return x == ".svn" || x == ".git" || x == "node_modules" || x == ".env" || x.StartsWith(".env.", StringComparison.Ordinal)
                || x == "id_rsa" || x == "id_ed25519" || x.EndsWith(".pem", StringComparison.Ordinal) || x.EndsWith(".key", StringComparison.Ordinal)
                || x.EndsWith(".pfx", StringComparison.Ordinal) || x.EndsWith(".p12", StringComparison.Ordinal)
                || x == "credentials" || x == "secrets.json";
        }
        static void CheckNoReparse(string path)
        {
            for (var p = Path.GetFullPath(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            {
                if ((File.Exists(p) || Directory.Exists(p)) && (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Symbolic links and junctions are not allowed.");
            }
        }
        string Target(string? path, bool file)
        {
            path = string.IsNullOrWhiteSpace(path) ? "." : path!;
            if (Path.IsPathRooted(path) || path.IndexOfAny(new[] { ':', '@', '"', '\0', '\r', '\n' }) >= 0)
                throw new ArgumentException("Only relative SVN paths are allowed.");
            if (path == ".")
            {
                if (file) throw new ArgumentException("An explicit file, not a folder, is required.");
                return ".";
            }
            var parts = path.Split(new[] { '/', '\\' }, StringSplitOptions.None);
            string current = _root;
            foreach (var segment in parts)
            {
                if (segment.Length == 0 || segment == "." || segment == ".." || Denied(segment)
                    || segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal)
                    || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || Regex.IsMatch(segment, @"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new ArgumentException("Unsafe or sensitive SVN path.");
                current = Path.Combine(current, segment);
                CheckNoReparse(current);
                if (Directory.Exists(Path.Combine(current, ".svn"))) throw new ArgumentException("Nested SVN working copies are not allowed.");
            }
            if (file && (!File.Exists(current) || Directory.Exists(current)))
                throw new ArgumentException("An existing file, not a folder, is required.");
            // Reject @ in v1: SVN commands differ in peg-revision parsing (e.g. local diff).
            return string.Join("/", parts);
        }

        async Task<string> Execute(string name, JsonElement arguments)
        {
            if (!Names.Contains(name)) throw new ArgumentException("Unknown or write-capable SVN tool.");
            if (arguments.ValueKind != JsonValueKind.Object && arguments.ValueKind != JsonValueKind.Undefined)
                throw new ArgumentException("arguments must be an object.");
            if (arguments.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in arguments.EnumerateObject())
                {
                    bool allowed = field.Name == "path" || (field.Name == "revision" && (name == "svn_cat" || name == "svn_blame"))
                        || (field.Name == "encoding" && (name == "svn_cat" || name == "svn_diff" || name == "svn_blame"));
                    if (!allowed) throw new ArgumentException("Unsupported argument: " + field.Name);
                }
            }
            var encoding = StringArg(arguments, "encoding");
            if (encoding is not null && encoding != "utf8" && encoding != "cp949")
                throw new ArgumentException("encoding must be utf8 or cp949.");
            var revision = StringArg(arguments, "revision") ?? "BASE";
            if (!Revision.IsMatch(revision)) throw new ArgumentException("Invalid SVN revision.");
            if (!_remote && (name == "svn_log" || name == "svn_blame" || revision != "BASE"))
                throw new ArgumentException("Repository history access is disabled; launch with --allow-remote only on an authorized network.");
            var target = Target(StringArg(arguments, "path"), name == "svn_diff" || name == "svn_cat" || name == "svn_blame");
            string[] argv = name switch
            {
                "svn_status" => new[] { "status", "--xml", "--ignore-externals" },
                "svn_diff" => new[] { "diff", "--internal-diff" },
                "svn_info" => new[] { "info", "--xml" },
                "svn_log" => new[] { "log", "--xml", "-l", "30", "-r", "HEAD:1" },
                "svn_blame" => new[] { "blame", "-r", revision },
                _ => new[] { "cat", "-r", revision },
            };
            if (name == "svn_diff" || (name == "svn_cat" && revision == "BASE"))
                await RequireCachedPristine(target).ConfigureAwait(false);
            var bytes = await RunSvn(argv, target).ConfigureAwait(false);
            string text;
            if (name == "svn_status" || name == "svn_info" || name == "svn_log")
            {
                var xml = ParseXml(bytes);
                if (name == "svn_status")
                {
                    var safe = new List<string>();
                    foreach (var entry in xml.Descendants("entry"))
                    {
                        var path = (string?)entry.Attribute("path") ?? "";
                        try { Target(path, false); } catch (ArgumentException) { continue; }
                        var status = entry.Element("wc-status");
                        if (status is not null) safe.Add(((string?)status.Attribute("item") ?? "?") + " " + path + " (props: " + ((string?)status.Attribute("props") ?? "?") + ")");
                    }
                    text = safe.Count == 0 ? "(no visible changes; sensitive paths omitted)" : string.Join("\n", safe);
                }
                else if (name == "svn_info")
                {
                    var entry = xml.Descendants("entry").FirstOrDefault() ?? throw new InvalidOperationException("No SVN info returned.");
                    text = "revision: " + (string?)entry.Attribute("revision") + "\nkind: " + (string?)entry.Attribute("kind")
                        + "\nlast changed revision: " + (string?)entry.Element("commit")?.Attribute("revision");
                }
                else text = string.Join("\n", xml.Descendants("logentry").Select(e => "r" + (string?)e.Attribute("revision") + " "
                    + (string?)e.Element("date") + " " + (string?)e.Element("author") + " " + (string?)e.Element("msg")));
            }
            else
            {
                try { text = encoding == "cp949" ? Encoding.GetEncoding(949).GetString(bytes) : Utf8.GetString(bytes); }
                catch (DecoderFallbackException) { text = Encoding.GetEncoding(949).GetString(bytes) + "\n[Non-UTF-8 output; decoded as CP949.]"; }
            }
            return text.Length > MaxReply ? text.Substring(0, MaxReply) + "\n[Output truncated; narrow the request.]" : text.Length == 0 ? "(empty result)" : text;
        }

        static XDocument ParseXml(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxOutput });
            return XDocument.Load(reader);
        }
        async Task RequireCachedPristine(string target)
        {
            // SVN 1.15 Pristines On Demand can silently contact the server and hydrate
            // .svn even for BASE cat or a "local" diff. Refuse this mode rather than
            // allowing an offline operation to make network requests or hydrate metadata.
            var info = ParseXml(await RunSvn(new[] { "info", "--xml" }, target).ConfigureAwait(false));
            var wc = info.Descendants("wc-info").FirstOrDefault() ?? throw new InvalidOperationException("Missing working-copy information.");
            var wcRoot = (string?)wc.Element("wcroot-abspath");
            if (wcRoot is null || !Path.GetFullPath(wcRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Equals(_root, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Target does not belong to this working copy.");
            var pristine = (string?)wc.Element("store-pristine");
            var format = (string?)wc.Element("wc-format");
            if (pristine is not null && pristine != "yes" || format is not null && (!int.TryParse(format, out var number) || number >= 32 && pristine != "yes"))
                throw new InvalidOperationException("Pristines On Demand or unknown working-copy format: offline diff and BASE cat are disabled.");
        }

        // The fixed argument list never takes raw command-line options from the model.
        // Windows quoting doubles backslashes at the end of the argument.
        static string Quote(string value)
        {
            if (value.Contains("\"")) throw new ArgumentException("Quotes are not allowed in SVN arguments.");
            return "\"" + value + new string('\\', value.Reverse().TakeWhile(c => c == '\\').Count()) + "\"";
        }
        async Task<byte[]> RunSvn(string[] command, string target)
        {
            var args = command.Concat(new[] { "--non-interactive", "--no-auth-cache" });
            if (_configDir is not null) args = args.Concat(new[] { "--config-dir", _configDir });
            args = args.Concat(new[] { "--", target });
            var psi = new ProcessStartInfo(_exe, string.Join(" ", args.Select(Quote)))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            // Do not forward API keys and other secrets into svn.exe.
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SystemRoot", "WINDIR", "PATH", "PATHEXT", "COMSPEC", "TEMP", "TMP", "APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "HOME", "USERNAME", "USERDOMAIN", "SYSTEMDRIVE" };
            foreach (string key in psi.EnvironmentVariables.Keys.Cast<string>().ToArray())
                if (!allowed.Contains(key)) psi.EnvironmentVariables.Remove(key);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start svn.exe.");
            process.StandardInput.Close();
            var stdout = ReadBounded(process.StandardOutput.BaseStream);
            var stderr = ReadBounded(process.StandardError.BaseStream);
            var exit = Task.Run(() => process.WaitForExit(TimeoutMs));
            try
            {
                var streams = Task.WhenAll(stdout, stderr);
                var completed = await Task.WhenAny(streams, Task.Delay(TimeoutMs)).ConfigureAwait(false);
                if (completed != streams)
                    throw new TimeoutException("SVN response exceeded the time limit.");
                var result = await stdout.ConfigureAwait(false);
                await stderr.ConfigureAwait(false);
                if (!await exit.ConfigureAwait(false)) throw new TimeoutException("SVN process exceeded the time limit.");
                if (process.ExitCode != 0) throw new InvalidOperationException("svn.exe exited with code " + process.ExitCode + ". Check working copy, permissions and connectivity.");
                // SVN status may exit 0 with a warning for an invalid working copy.
                if (stderr.Result.Length != 0) throw new InvalidOperationException("svn.exe reported a warning. Check the working copy and retry.");
                return result;
            }
            finally
            {
                if (!process.HasExited) { try { process.Kill(); } catch (InvalidOperationException) { } }
            }
        }
        static async Task<byte[]> ReadBounded(Stream stream)
        {
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (output.Length + count > MaxOutput) throw new InvalidOperationException("SVN output exceeded 4 MiB; narrow the query.");
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
    }
}
