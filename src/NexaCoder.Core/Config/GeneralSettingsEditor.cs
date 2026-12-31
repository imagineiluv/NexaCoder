using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;

namespace NexaCoder.Core.Config
{
    public sealed class GeneralSettingsField
    {
        internal GeneralSettingsField(string tab, string key, string kind, string configured, string effective, string source, bool shadowed)
        { Tab = tab; Key = key; Kind = kind; Configured = configured; Effective = effective; Source = source; Shadowed = shadowed; }
        public string Tab { get; }
        public string Key { get; }
        public string Kind { get; }
        public string Configured { get; }
        public string Effective { get; }
        public string Source { get; }
        public bool Shadowed { get; }
        public bool Credential => Kind == "credential";
    }

    // Only allow known setting paths; do not display arbitrary config objects containing auth material.
    public sealed class GeneralSettingsEditor
    {
        readonly string _root, _user;
        readonly string? _app;
        readonly SettingsSnapshot _snapshot;
        readonly JsonObject _document, _appDocument, _repoDocument;
        readonly NexaConfig _initial;
        readonly List<GeneralSettingsField> _fields = new();
        static readonly string[] RolePaths = { "llm.escalation", "llm.visionModel", "agent.subagent.llm" };
        public IReadOnlyList<GeneralSettingsField> Fields => _fields;
        public string TargetPath { get; }
        public string ProjectPath { get; }
        public string Sources { get; }
        public string? BackupPath { get; private set; }
        bool _saved;
        public static GeneralSettingsEditor Open(string root, string? appPath) => Open(root, appPath, NexaConfig.UserConfigPath);
        internal static GeneralSettingsEditor Open(string root, string? appPath, string userPath) => new(root, appPath, userPath);

        GeneralSettingsEditor(string root, string? appPath, string userPath)
        {
            _root = Path.GetFullPath(root); _app = appPath; _user = Path.GetFullPath(userPath);
            TargetPath = Path.GetFullPath(NexaConfig.ExistingFile(_user));
            var project = Path.Combine(_root, NexaConfig.ProjectFileName);
            if (SamePath(TargetPath, NexaConfig.ExistingFile(project)) || appPath != null && SamePath(TargetPath, NexaConfig.ExistingFile(appPath)))
                throw new InvalidDataException("Personal settings must be separate from application and project configuration.");
            _snapshot = new SettingsSnapshot(new[] { _user, project, _app }.Where(p => p != null).SelectMany(p => new[] { p!, Path.ChangeExtension(p!, ".json"), Path.ChangeExtension(p!, ".yaml"), Path.ChangeExtension(p!, ".yml") }));
            _document = SettingsSnapshot.Read(TargetPath);
            _appDocument = _app == null ? new JsonObject() : SettingsSnapshot.Read(NexaConfig.ExistingFile(_app));
            var repoPath = NexaConfig.ExistingFile(project);
            ProjectPath = repoPath;
            _repoDocument = _app != null && SamePath(repoPath,NexaConfig.ExistingFile(_app)) ? new JsonObject() : SettingsSnapshot.Read(repoPath);
            _initial = Load(null);
            var paths = new[] { _app, _user, project }.Where(p => p != null).Select(p => NexaConfig.ExistingFile(p!));
            Sources = string.Join(Environment.NewLine, paths.Select(p => p + (File.Exists(p) ? "" : " (not created)"))) +
                Environment.NewLine + "Application → personal → repository → environment (last wins). Company policy always restricts. Session model choice may differ until reload.";
            AddLlm("Model roles", "llm");
            foreach (var role in RolePaths) { AddField("Model roles",role,"role"); AddLlm("Model roles", role); }
            Add("Agent & reasoning", "agent", "maxSteps:int requestTimeoutSeconds:int progressIntervalSeconds:int profile:text modelProfiles:json thinking:text architect:text pipeline:text editStyle:text connectedCode:text recipes:text skills:text askForSkills:bool syntaxCheck:text semanticCheck:text autoUsing:bool autoAddToProject:bool selfReview:bool fixToolCalls:bool locateNames:bool checkMissing:bool codeFlow:bool codeFlowParts:int showReasoning:bool doomLoopThreshold:int compaction:text memory:bool shortTools:text csharpTools:text nextStepHints:text fileTaskContract:text semanticRequestHints:text revertWorseEdits:bool editVotes:nullableInt freshStarts:nullableInt testVotes:int readDigest:text pruneThreshold:number similarExample:bool examplesFolder:masked requestMapChars:nullableInt typeMapChars:int fallbackCodePage:nullableInt");
            Add("Agent & reasoning", "agent.router", "enabled:bool smallModelsOnly:bool reroute:text listHiddenTools:bool alwaysOffer:json neverOffer:json");
            Add("Agent & reasoning", "agent.subagent", "enabled:bool kinds:json maxPerTurn:int maxParallel:int maxResultChars:int timeoutSeconds:nullableInt offer:text");
            Add("Agent & reasoning", "agent.subagent.maxSteps", "explore:int review:int edit:int architect:int");
            Add("Agent & reasoning", "agent.goal", "cumulativeLimits:bool maxRounds:int maxTotalSteps:int maxMinutes:int noProgressRounds:int judge:text reproduceFirst:bool judgeVotes:int attempts:int attemptsAtOnce:int");
            Add("Build & limits", "build", "target:masked tool:text msBuildPath:masked vsTestPath:masked configuration:text buildCommand:masked testCommand:masked timeoutSeconds:int commandTimeoutSeconds:int verify:text relatedTests:text maxFixAttempts:int checks:maskedJson");
            Add("Build & limits", "limits", "readMaxLines:int readMaxBytes:int lineMaxChars:int grepMaxResults:int globMaxResults:int findSymbolMaxResults:int findReferencesMaxResults:int toolOutputMaxChars:int maxFileBytes:long imageMaxSide:int");
            Add("Permissions & network", "", "autoApprove:bool permissions:maskedJson");
            foreach (var action in PermissionEngine.BuiltInDefaults.Keys) AddField("Permissions & network","defaultPermissions."+action,"effect");
            Add("Permissions & network", "web", "enabled:bool timeoutSeconds:int proxy:masked allowDomains:json denyDomains:json privateHosts:json maxChars:int maxDownloadBytes:int");
            Add("Permissions & network", "web.search", "provider:text url:url apiKey:credential maxResults:int model:text language:text");
            Add("Permissions & network", "computer", "enabled:bool timeoutSeconds:int");
            Add("Permissions & network", "wiki", "enabled:bool path:masked indexChars:int");
            _snapshot.Check();
        }

        void AddLlm(string tab, string prefix)
        {
            Add(tab, prefix, "baseUrl:url model:text apiKey:credential contextWindow:int maxOutputTokens:int temperature:number topP:number topK:nullableInt repetitionPenalty:number seed:nullableLong toolMode:text streamUsage:bool parallelToolCalls:nullableBool forceToolOnNudge:bool vision:nullableBool proxy:masked idleTimeoutSeconds:int streamPauseSeconds:int sendReasoning:nullableBool reasoningEffort:text harmonyStopTokens:nullableBool");
        }

        void Add(string tab, string prefix, string entries)
        {
            foreach (var item in entries.Split(' '))
            {
                var pair = item.Split(':'); var key = prefix.Length == 0 ? pair[0] : prefix + "." + pair[0]; var kind = pair[1];
                AddField(tab,key,kind);
            }
        }

                void AddField(string tab,string key,string kind)
        {
            var raw=Read(_document,key);var actual=Effective(_initial,key);
            bool hasPersonal=Has(_document,key);
            var environment = key switch { "llm.baseUrl"=>"NEXACODER_BASE_URL", "llm.apiKey"=>"NEXACODER_API_KEY", "llm.model"=>"NEXACODER_MODEL", "llm.contextWindow"=>"NEXACODER_CONTEXT_WINDOW", _=>null };
            bool hasEnvironment=environment!=null&&!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environment));
            bool repoAllowed=!(key=="llm.apiKey"||key=="autoApprove"||key.StartsWith("web.")||key.StartsWith("computer.")||
                key=="permissions"||key.StartsWith("defaultPermissions.")||RolePaths.Any(r=>key==r||key.StartsWith(r+".")));
            var source=hasEnvironment?"Environment":repoAllowed&&Has(_repoDocument,key)?"Repository":hasPersonal?"Personal":Has(_appDocument,key)?"Application":"Default";
            bool shadowed=hasPersonal&&(source=="Repository"||source=="Environment")&&!JsonNode.DeepEquals(raw,actual);
            if(hasPersonal&&source=="Personal"&&kind!="credential"&&kind!="role"&&!JsonNode.DeepEquals(raw,actual)&&!string.Equals(AsText(raw),AsText(actual),StringComparison.OrdinalIgnoreCase))
            {source="Policy / merged";shadowed=true;}
            if(key=="permissions")source="Merged rules";
            if(source=="Default"&&RolePaths.Any(r=>key.StartsWith(r+".",StringComparison.Ordinal))&&actual!=null)source="Inherited primary / role default";
            var configured=kind=="credential" && raw is JsonValue v && v.TryGetValue<string>(out var reference) && reference.Length>0&&ValidCredential(reference)
                ? "(environment reference)" : Display(raw,kind);
            _fields.Add(new GeneralSettingsField(tab,key,kind,configured,Display(actual,kind),source,shadowed));
        }
        static bool Has(JsonObject doc,string key)
        {
            JsonNode? current=doc;var parts=key.Split('.');
            foreach(var part in parts)
            {
                if (!(current is JsonObject obj))return false;
                var match=obj.FirstOrDefault(p=>p.Key.Equals(part,StringComparison.OrdinalIgnoreCase));
                if(match.Key==null)return false;
                current=match.Value;
            }
            return true;
        }
        static string Display(JsonNode? value, string kind)
        {
            if (kind == "role") return value == null ? "false" : "true";
            if (kind == "credential" || kind.StartsWith("masked"))
                return value == null || value.ToString().Length == 0 ? "(not set)" : "(set; hidden)";
            if (value == null) return "(not set)";
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
            if (kind == "url" && !SafeUrl(text, out _)) return "(unsafe URL; hidden)";
            return text;
        }
        static JsonNode? Effective(NexaConfig config, string key)
        {
            object? current = config;
            string path = key;
            var role = RolePaths.FirstOrDefault(r=>key.StartsWith(r+".",StringComparison.Ordinal));
            if(role != null)
            {
                if (!(Effective(config,role) is JsonObject roleOptions)) return null;
                current=config.Llm.With(roleOptions);path=key.Substring(role.Length+1);
            }
            foreach (var part in path.Split('.'))
            {
                if (current is JsonObject node) current = Find(node, part);
                else if (current is System.Collections.IDictionary dictionary) current = dictionary.Contains(part) ? dictionary[part] : null;
                else if (current != null)
                {
                    var property = current.GetType().GetProperties().FirstOrDefault(p => p.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
                    current = property?.GetValue(current);
                }
                else return null;
            }
            if (current == null && key.StartsWith("defaultPermissions.") && PermissionEngine.BuiltInDefaults.TryGetValue(key.Substring("defaultPermissions.".Length),out var builtIn)) current=builtIn;
            return current is JsonNode n ? n : current == null ? null : JsonSerializer.SerializeToNode(current, NexaConfig.JsonOptions);
        }
        static JsonNode? Find(JsonObject? obj, string key) => obj?.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
        static string Key(JsonObject obj, string key) => obj.Select(p => p.Key).FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;
        static JsonNode? Read(JsonObject doc, string key)
        {
            JsonNode? value = doc;
            foreach (var part in key.Split('.')) value = Find(value as JsonObject, part);
            return value;
        }
        static void Set(JsonObject doc, string key, JsonNode? value)
        {
            var parts = key.Split('.'); var obj = doc;
            foreach (var part in parts.Take(parts.Length - 1))
            {
                var actual = Key(obj, part);
                if (obj[actual] == null) obj[actual] = new JsonObject();
                if (!(obj[actual] is JsonObject child)) throw new InvalidDataException("Settings section is not an object: " + part);
                obj = child;
            }
            obj[Key(obj, parts.Last())] = value?.DeepClone();
        }
        static bool SamePath(string a, string b) => Path.GetFullPath(a).Equals(Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        internal static bool SafeUrl(string value, out Uri? uri)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out uri) && (uri.Scheme == "http" || uri.Scheme == "https") &&
                uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
        }
        internal static bool ValidCredential(string value) => value.Length == 0 || Regex.IsMatch(value, @"^\$\{[A-Za-z_][A-Za-z0-9_]*\}$");
        static string AsText(JsonNode? node) => node == null ? "" : node.ToString();
        string OwnerEndpoint(JsonObject personal) => Has(personal,"llm.baseUrl") ? AsText(Read(personal,"llm.baseUrl")) :
            Has(_appDocument,"llm.baseUrl") ? AsText(Read(_appDocument,"llm.baseUrl")) : new NexaCoder.Core.Llm.LlmOptions().BaseUrl;
        NexaConfig Load(JsonObject? draft)
        {
            try { return NexaConfig.LoadDraft(_root, _app, _user, draft == null ? null : TargetPath, draft); }
            catch { throw new InvalidDataException("Settings could not be loaded or are disallowed by company policy. Review the owning configuration file."); }
        }

        JsonNode? Parse(GeneralSettingsField field, string value)
        {
            value = value.Trim();
            var kind = field.Kind;
            if (kind == "credential")
            {
                if (!ValidCredential(value)) throw new InvalidDataException("Credentials must be blank (clear) or an environment reference, e.g. ${LOCAL_MODEL_KEY}.");
                return JsonValue.Create(value);
            }
            if (field.Key.EndsWith(".model",StringComparison.Ordinal) && value.Length==0) throw new InvalidDataException("Model ID is required.");
            if (value.Length == 0 && (kind.StartsWith("nullable") || kind == "number" || kind == "masked" || kind == "text")) return null;
            if (kind == "url")
            {
                if (!SafeUrl(value, out var uri)) throw new InvalidDataException("Enter an HTTP(S) URL without embedded credentials, query or fragment.");
                if ((field.Key.EndsWith("baseUrl", StringComparison.Ordinal) && CompanyPolicy.Current.RefuseLlm(uri!) != null) || (field.Key == "web.search.url" && CompanyPolicy.Current.RefuseWeb(uri!) != null))
                    throw new InvalidDataException("This model endpoint is refused by company policy.");
                return JsonValue.Create(value);
            }
            if (kind == "effect")
            {
                if (!new[] {"allow","ask","deny"}.Contains(value)) throw new InvalidDataException("Use allow, ask or deny.");
                return JsonValue.Create(value);
            }
            if (kind == "bool" || kind == "nullableBool")
            {
                if (!bool.TryParse(value, out var b)) throw new InvalidDataException(field.Key + ": use true or false."); return JsonValue.Create(b);
            }
            if (kind == "int" || kind == "nullableInt")
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0 || n == 0 && (field.Key.EndsWith("contextWindow") || field.Key.EndsWith("maxOutputTokens")))
                    throw new InvalidDataException(field.Key + ": invalid integer."); return JsonValue.Create(n);
            }
            if (kind == "long" || kind == "nullableLong")
            {
                if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) throw new InvalidDataException(field.Key + ": invalid integer."); return JsonValue.Create(n);
            }
            if (kind == "number")
            {
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || double.IsInfinity(n) || double.IsNaN(n) || n < 0)
                    throw new InvalidDataException(field.Key + ": invalid number."); return JsonValue.Create(n);
            }
            if (kind == "json" || kind == "maskedJson")
            {
                try { return JsonNode.Parse(value) ?? throw new InvalidDataException(field.Key + ": JSON value required."); }
                catch (JsonException) { throw new InvalidDataException(field.Key + ": invalid JSON."); }
            }
            if (field.Key.EndsWith(".proxy",StringComparison.Ordinal) && value!="none" && value!="system" && !SafeUrl(value,out _)) throw new InvalidDataException("Proxy must be none, system or an HTTP(S) URL without embedded credentials.");
            if (field.Key.EndsWith(".toolMode",StringComparison.Ordinal) && value != "native" && value != "text")
                throw new InvalidDataException("Tool mode must be native or text.");
            if (field.Key == "agent.profile" && !new[] { "auto","small","full","gpt-oss" }.Contains(value))
                throw new InvalidDataException("Invalid client profile.");
            if (field.Key.EndsWith(".model",StringComparison.Ordinal) && string.IsNullOrWhiteSpace(value))
                throw new InvalidDataException("Model ID is required.");
            if (value.Length > 4096) throw new InvalidDataException(field.Key + ": value is too long.");
            return JsonValue.Create(value);
        }

        public bool Save(IReadOnlyDictionary<string, string> changes) => SaveCore(changes, null);
        public bool Activate(ModelPreset preset)
        {
            preset.Validate();
            return SaveCore(preset.Patch(), preset);
        }
        bool SaveCore(IReadOnlyDictionary<string,string> changes, ModelPreset? preset)
        {
            _snapshot.Check();
            if (_saved) throw new InvalidDataException("Reopen settings before editing again.");
            if (changes.Count == 0) return false;
            var draft = (JsonObject)_document.DeepClone();
            var parsed = new Dictionary<string, JsonNode?>();
            var roleToggles = new Dictionary<string,bool>();
            foreach (var role in RolePaths)
            {
                if (!changes.TryGetValue(role,out var text)) continue;
                if (!bool.TryParse(text,out var enable)) throw new InvalidDataException("Role toggle requires true or false.");
                if (!enable && changes.Keys.Any(k => k.StartsWith(role+".",StringComparison.Ordinal)))
                    throw new InvalidDataException("Do not edit fields of a role while disabling it.");
                roleToggles[role]=enable;
                if (!enable) Set(draft,role,null);
                else if (!(Read(draft,role) is JsonObject)) Set(draft,role,new JsonObject());
            }
            foreach (var pair in changes)
            {
                if (roleToggles.ContainsKey(pair.Key)) continue;
                var field = _fields.FirstOrDefault(f => f.Key == pair.Key) ?? throw new InvalidDataException("Unknown setting.");
                var value = Parse(field, pair.Value);
                parsed.Add(pair.Key, value);
                Set(draft, pair.Key, value);
            }
            if (preset != null)
            {
                var map = Read(draft, "agent.modelProfiles") as JsonObject ?? new JsonObject();
                var updated = (JsonObject)map.DeepClone(); updated[Key(updated, preset.Model)] = preset.Profile;
                Set(draft, "agent.modelProfiles", updated);
                // Never carry opaque request headers/body across a changed model server.
                if (!NexaConfig.SameServer(_initial.Llm.BaseUrl, preset.BaseUrl) && _initial.Llm.ExtraBody != null)
                    throw new InvalidDataException("Existing advanced request body may contain credentials. Review the raw owner config before changing endpoint.");
            }
            if (parsed.ContainsKey("web.search.provider") &&
                !string.Equals(_initial.Web.Search.Provider,AsText(parsed["web.search.provider"]),StringComparison.OrdinalIgnoreCase) &&
                !parsed.ContainsKey("web.search.apiKey"))
                throw new InvalidDataException("Changing search provider requires explicit credential clear or a new environment reference.");
            foreach(var role in RolePaths)
            {
                bool enabling=roleToggles.TryGetValue(role,out var enabled)&&enabled;
                if (Effective(_initial,role)==null&&parsed.Keys.Any(k=>k.StartsWith(role+".",StringComparison.Ordinal))&&!enabling)
                    throw new InvalidDataException("Explicitly enable the alternate model role before changing its settings.");
                if(enabling && string.IsNullOrWhiteSpace(AsText(Read(draft,role+".model")??Read(_appDocument,role+".model"))))
                    throw new InvalidDataException("An enabled alternate role needs an explicit model ID.");
            }
            var next = Load(draft);
            if (parsed.TryGetValue("web.search.apiKey",out var webKey)&&AsText(webKey).Length==0&&!string.IsNullOrEmpty(next.Web.Search.ApiKey))
                throw new InvalidDataException("An inherited search credential remains active. Set an explicit environment reference instead of clearing it.");
            foreach (var role in roleToggles)
            {
                var actual = Effective(next,role.Key);
                if (role.Value && (actual == null || string.IsNullOrWhiteSpace(AsText(Effective(next,role.Key+".model")))) || !role.Value && actual != null)
                    throw new InvalidDataException("An enabled alternate role needs an explicit model ID; disabled roles must not be inherited.");
            }
            // Llm.With can inherit opaque ExtraBody when two models share an ID. Do not redirect
            // a role's body (which can contain auth material) to a different host even if its key is cleared.
            foreach(var role in RolePaths)
            {
                bool affected=roleToggles.ContainsKey(role)||parsed.Keys.Any(k=>k.StartsWith(role+".",StringComparison.Ordinal))||parsed.ContainsKey("llm.model")||parsed.ContainsKey("llm.baseUrl");
                if(!affected||Effective(next,role)==null)continue;
                var roleUrl=AsText(Effective(next,role+".baseUrl"));
                if(!SafeUrl(roleUrl,out var roleUri)||CompanyPolicy.Current.RefuseLlm(roleUri!)!=null)
                    throw new InvalidDataException("The alternate model endpoint is invalid or refused by company policy.");
                if(!NexaConfig.SameServer(next.Llm.BaseUrl,roleUrl)&&Effective(next,role+".extraBody")!=null)
                    throw new InvalidDataException("An alternate model may inherit an advanced request body containing credentials. Review its raw owner settings before using another endpoint.");
            }
            foreach (var prefix in new[] { "llm", "llm.escalation", "llm.visionModel", "agent.subagent.llm", "web.search" })
            {
                var urlKey = prefix == "web.search" ? prefix + ".url" : prefix + ".baseUrl";
                var authKey = prefix + ".apiKey";
                bool primary = prefix == "llm";
                if (parsed.ContainsKey(urlKey))
                {
                    var oldUrl = AsText(Effective(_initial,urlKey)); var newUrl = AsText(Effective(next,urlKey));
                    if (!NexaConfig.SameServer(oldUrl,newUrl) || primary && !NexaConfig.SameServer(OwnerEndpoint(_document),OwnerEndpoint(draft)))
                    {
                        if (primary && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXACODER_API_KEY")))
                            throw new InvalidDataException("NEXACODER_API_KEY overrides authentication. Clear or rebind it outside NexaCoder before changing server.");
                        if (!parsed.ContainsKey(authKey))
                            throw new InvalidDataException("Changing server requires explicit credential clear or a new environment reference for that role.");
                        if (primary && (_initial.Llm.ExtraBody != null || _initial.Llm.Escalation != null || _initial.Llm.VisionModel != null || _initial.Agent.Subagent.Llm != null))
                            throw new InvalidDataException("Advanced request body or alternative model roles may inherit the old server. Review the owning configuration before changing the primary endpoint.");
                    }
                }
                if (parsed.ContainsKey(authKey) && primary && (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXACODER_API_KEY")) ||
                    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXACODER_BASE_URL"))))
                    throw new InvalidDataException("Environment overrides model authentication or destination. Review them outside NexaCoder first.");
            }
            foreach (var pair in parsed)
            {
                if (pair.Key.EndsWith(".apiKey", StringComparison.Ordinal)) continue; // loader expands environment references; never serialize them back.
                if (pair.Key == "permissions" || pair.Key == "defaultPermissions" || pair.Key == "agent.modelProfiles") continue; // merged collection semantics
                var effective = Effective(next,pair.Key);
                if (!JsonNode.DeepEquals(effective,pair.Value))
                    throw new InvalidDataException("A higher-priority source or policy overrides '" + pair.Key + "'. Review that source before saving.");
            }
            if (preset != null && (next.Agent.Profile != "auto" || !next.Agent.ModelProfiles.TryGetValue(preset.Model,out var profile) || profile != preset.Profile))
                throw new InvalidDataException("A repository or policy overrides the selected model profile.");
            if (JsonNode.DeepEquals(draft,_document)) return false;
            BackupPath = _snapshot.Write(TargetPath,draft,"general-settings-backups");
            _saved = true;
            return true;
        }
    }

    internal sealed class SettingsSnapshot
    {
        readonly Dictionary<string,byte[]?> _bytes;
        readonly Dictionary<string,string?> _environment;
        public SettingsSnapshot(IEnumerable<string> paths)
        {
            _bytes = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p, Bytes, StringComparer.OrdinalIgnoreCase);
            _environment = new[] { "NEXACODER_API_KEY","NEXACODER_BASE_URL","NEXACODER_MODEL","NEXACODER_CONTEXT_WINDOW","NEXACODER_USER_DIR" }
                .ToDictionary(k => k, Environment.GetEnvironmentVariable);
        }
        static byte[]? Bytes(string path)
        {
            if (!PathUtil.IsSafePath(path)) throw new InvalidDataException("Settings path is unsafe (link or reparse point).");
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 1024*1024) throw new InvalidDataException("Settings exceed 1 MiB.");
            return File.ReadAllBytes(path);
        }
        public void Check()
        {
            foreach (var pair in _bytes)
            {
                var current = Bytes(pair.Key);
                if ((current == null) != (pair.Value == null) || current != null && !current.SequenceEqual(pair.Value!))
                    throw new InvalidDataException("A settings file changed outside this window. Close and reopen.");
            }
            foreach (var pair in _environment)
                if (pair.Value != Environment.GetEnvironmentVariable(pair.Key)) throw new InvalidDataException("Model environment changed. Close and reopen.");
        }
        public static JsonObject Read(string path)
        {
            if (!File.Exists(path)) return new JsonObject();
            try { return IsYaml(path) ? YamlConfig.Read(path) :
                JsonNode.Parse(File.ReadAllText(path),documentOptions:new JsonDocumentOptions { AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip }) as JsonObject ?? throw new InvalidDataException("Object required."); }
            catch { throw new InvalidDataException("Settings are invalid; review their owning file."); }
        }
        static bool IsYaml(string path) => new[] { ".yaml", ".yml" }.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);
        static string Yaml(JsonObject obj)
        {
            var result = new StringBuilder();
            void Map(JsonObject map,int indent)
            {
                foreach (var p in map)
                {
                    result.Append(' ',indent).Append(JsonSerializer.Serialize(p.Key)).Append(':');
                    if (p.Value is JsonObject nested && nested.Count > 0) { result.AppendLine(); Map(nested,indent+2); }
                    else result.Append(' ').Append(p.Value?.ToJsonString() ?? "null").AppendLine();
                }
            }
            if (obj.Count==0) return "{}"+Environment.NewLine;
            Map(obj,0); return result.ToString();
        }
        public string? Write(string path,JsonObject draft,string backupName)
        {
            Check();
            path = Path.GetFullPath(path);
            var content = IsYaml(path) ? Yaml(draft) : draft.ToJsonString(NexaConfig.JsonOptions)+Environment.NewLine;
            if (Encoding.UTF8.GetByteCount(content)>1024*1024) throw new InvalidDataException("Settings exceed 1 MiB.");
            var folder = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            var temp=Path.Combine(folder,".settings-"+Guid.NewGuid().ToString("N")+Path.GetExtension(path));
            try
            {
                using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                { var data=Encoding.UTF8.GetBytes(content);stream.Write(data,0,data.Length);stream.Flush(true); }
                if (!JsonNode.DeepEquals(Read(temp),draft)) throw new InvalidDataException("Settings did not round trip.");
                Check();
                if (File.Exists(path))
                {
                    var dir=Path.Combine(folder,backupName);
                    if (!PathUtil.IsSafePath(dir)) throw new InvalidDataException("Backup folder is unsafe.");
                    Directory.CreateDirectory(dir);
                    var backup=Path.Combine(dir,Guid.NewGuid().ToString("N")+Path.GetExtension(path));
                    Check(); File.Replace(temp,path,backup);
                    _bytes[path]=Bytes(path);
                    return backup;
                }
                File.Move(temp,path); _bytes[path]=Bytes(path); return null;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
