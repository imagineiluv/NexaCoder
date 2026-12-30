using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Core.Config
{
    // Local client presets are not a server model registry. Credential is a reference only.
    public sealed class ModelPreset
    {
        public string Name { get; set; } = "";
        public string BaseUrl { get; set; } = "http://127.0.0.1:8080/v1";
        public string Model { get; set; } = "";
        public string Credential { get; set; } = "";
        public string Profile { get; set; } = "auto";
        public int ContextWindow { get; set; } = 32768;
        public int MaxOutputTokens { get; set; } = 25000;
        public double? Temperature { get; set; }
        public double? TopP { get; set; }
        public int? TopK { get; set; }
        public double? RepetitionPenalty { get; set; }
        public bool? Vision { get; set; }
        public string ToolMode { get; set; } = "native";
        public string? ReasoningEffort { get; set; }
        internal void Validate(bool checkPolicy=true)
        {
            if (string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || string.IsNullOrWhiteSpace(Model) || Model.Length > 128 || Model.Contains("*"))
                throw new InvalidDataException("Give each preset a name and exact model ID (no wildcard).");
            if (!GeneralSettingsEditor.SafeUrl(BaseUrl,out var uri) || checkPolicy && CompanyPolicy.Current.RefuseLlm(uri!) != null)
                throw new InvalidDataException("Model endpoint is invalid or refused by company policy.");
            if (Credential == null || !GeneralSettingsEditor.ValidCredential(Credential))
                throw new InvalidDataException("Use an environment reference or leave authentication blank; keys are never stored in presets.");
            if (!new[] { "auto","full","small","gpt-oss" }.Contains(Profile) || !new[] { "native","text" }.Contains(ToolMode))
                throw new InvalidDataException("Invalid client profile or tool mode.");
            if (ContextWindow<=0 || MaxOutputTokens<=0 || TopK<0 || Temperature<0 || TopP<0 || TopP>1 || RepetitionPenalty<0)
                throw new InvalidDataException("Invalid model context or sampling values.");
        }
        internal IReadOnlyDictionary<string,string> Patch()
        {
            string Value(object? o) => o is bool b ? (b ? "true":"false") : Convert.ToString(o,CultureInfo.InvariantCulture) ?? "";
            return new Dictionary<string,string> {
                ["llm.baseUrl"]=BaseUrl,["llm.model"]=Model,["llm.apiKey"]=Credential,["llm.contextWindow"]=Value(ContextWindow),
                ["llm.maxOutputTokens"]=Value(MaxOutputTokens),["llm.temperature"]=Value(Temperature),["llm.topP"]=Value(TopP),
                ["llm.topK"]=Value(TopK),["llm.repetitionPenalty"]=Value(RepetitionPenalty),["llm.vision"]=Value(Vision),
                ["llm.toolMode"]=ToolMode,["llm.reasoningEffort"]=ReasoningEffort ?? "",["agent.profile"]="auto"
            };
        }
    }
    public sealed class ModelPresetRegistry
    {
        readonly SettingsSnapshot _snapshot;
        public string Path { get; }
        public IReadOnlyList<ModelPreset> Entries { get; private set; }
        public static ModelPresetRegistry Open() => Open(System.IO.Path.Combine(NexaConfig.UserFolder,"models.json"));
        public static ModelPresetRegistry Open(string path) => new(path);
        ModelPresetRegistry(string path)
        {
            Path=System.IO.Path.GetFullPath(path);
            _snapshot=new SettingsSnapshot(new[]{Path});
            var doc=SettingsSnapshot.Read(Path);
            try { Entries=doc["models"]?.Deserialize<List<ModelPreset>>(NexaConfig.JsonOptions) ?? new List<ModelPreset>(); }
            catch { throw new InvalidDataException("Local model registry is invalid."); }
            Validate(Entries,false); _snapshot.Check();
        }
        static void Validate(IEnumerable<ModelPreset> models,bool checkPolicy=true)
        {
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in models)
            {
                model.Validate(checkPolicy);
                if (!names.Add(model.Name.Trim())) throw new InvalidDataException("Model preset names must be unique.");
                if (names.Count > 256) throw new InvalidDataException("At most 256 local model presets are supported.");
            }
        }
        public void Save(IEnumerable<ModelPreset> entries)
        {
            var models=entries.ToList(); Validate(models);
            var doc=SettingsSnapshot.Read(Path); doc["models"]=JsonSerializer.SerializeToNode(models,NexaConfig.JsonOptions);
            _snapshot.Write(Path,doc,"model-presets-backups"); Entries=models;
        }
    }
}
