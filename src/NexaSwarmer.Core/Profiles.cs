using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NexaSwarmer.Core
{
    public sealed class RoleModel
    {
        public string Endpoint { get; set; } = "";
        public string Model { get; set; } = "";
        public string? ApiKeyEnvironment { get; set; }

        internal string Validate()
        {
            if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https") ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                string.IsNullOrWhiteSpace(Model) || Model.Length > 256 || Model.Any(char.IsControl))
                throw new ArgumentException("Explicit HTTP(S) model endpoint and model are required; URL credentials are not allowed.");
            if (!string.IsNullOrEmpty(ApiKeyEnvironment) && !Regex.IsMatch(ApiKeyEnvironment, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant))
                throw new ArgumentException("Use an environment variable name, never a literal credential.");
            if (!string.IsNullOrEmpty(ApiKeyEnvironment) && uri.Scheme != "https" && !uri.IsLoopback)
                throw new ArgumentException("A credential-bearing endpoint must use HTTPS or loopback.");
            return uri.AbsoluteUri.TrimEnd('/');
        }

        internal RoleModel Copy() => new RoleModel { Endpoint = Endpoint, Model = Model, ApiKeyEnvironment = ApiKeyEnvironment };
    }

    public sealed class ProjectProfile
    {
        public string Id { get; set; } = "";
        public string Repository { get; set; } = "";
        public string GitExecutable { get; set; } = "";
        public string ModelEndpoint { get; set; } = "";
        public string Model { get; set; } = "";
        public string? ApiKeyEnvironment { get; set; }
        // Override means a complete explicit connection, never a partial credential inheritance.
        public Dictionary<Stage, RoleModel> RoleModels { get; set; } = new Dictionary<Stage, RoleModel>();
        public bool EnableQaPlan { get; set; } // legacy profiles retain previous workflow; editor enables new projects
        public string TestExecutable { get; set; } = "";
        public List<string> TestArguments { get; set; } = new List<string>();
        public bool AllowTrustedExecution { get; set; }
        public int StageTimeoutSeconds { get; set; } = 900;

        public static bool IsModelRole(Stage stage) => stage == Stage.Plan || stage == Stage.QaPlan || stage == Stage.Develop || stage == Stage.Review;
        RoleModel DefaultModel() => new RoleModel { Endpoint = ModelEndpoint, Model = Model, ApiKeyEnvironment = ApiKeyEnvironment };
        public RoleModel ModelFor(Stage stage)
        {
            if (!IsModelRole(stage)) throw new ArgumentException("This stage has no model.");
            return RoleModels.TryGetValue(stage, out var role) ? role.Copy() : DefaultModel();
        }
        internal IEnumerable<RoleModel> Connections() => new[] { DefaultModel() }.Concat(RoleModels.Values);
        public IEnumerable<string> SecretReferences() => Connections().Select(m => m.ApiKeyEnvironment).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase);
        public string Revision() => ProfileCatalog.Digest(JsonSerializer.SerializeToUtf8Bytes(this, JobStore.Json));

        public void Validate()
        {
            ValidateDefinition();
            if (!AllowTrustedExecution) throw new ArgumentException("Enable trusted project execution explicitly in the owner configuration.");
        }
        public void ValidateDefinition()
        {
            if (string.IsNullOrWhiteSpace(Id) || Id.Length > 64 || Id.Any(c => !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '_' || c == '-')))
                throw new ArgumentException("Invalid project id.");
            if (string.IsNullOrEmpty(Repository) || string.IsNullOrEmpty(GitExecutable) || string.IsNullOrEmpty(TestExecutable) ||
                !Path.IsPathRooted(Repository) || !Directory.Exists(Repository) || !Path.IsPathRooted(GitExecutable) || !File.Exists(GitExecutable) ||
                !Path.IsPathRooted(TestExecutable) || !File.Exists(TestExecutable))
                throw new ArgumentException("Repository and executable paths must be existing absolute local paths.");
            if (RoleModels == null || RoleModels.Any(r => !IsModelRole(r.Key) || r.Value == null))
                throw new ArgumentException("Model overrides are supported only for plan, QA design, developer and review.");
            ValidateCredentialBindings(Connections());
            if (TestArguments == null || TestArguments.Count > 64 || TestArguments.Any(s => s == null || s.Length > 2000 || s.IndexOf('\0') >= 0) ||
                TestArguments.Sum(s => Regex.Matches(s, Regex.Escape("{trx}")).Count) != 1)
                throw new ArgumentException("Exactly one {trx} placeholder is required for the fresh evidence file.");
            if (StageTimeoutSeconds < 5 || StageTimeoutSeconds > 86400) throw new ArgumentException("Stage timeout must be 5–86400 seconds.");
        }

        internal static void ValidateCredentialBindings(IEnumerable<RoleModel> models)
        {
            var references = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in models)
            {
                var endpoint = model.Validate();
                if (string.IsNullOrEmpty(model.ApiKeyEnvironment)) continue;
                if (references.TryGetValue(model.ApiKeyEnvironment!, out var previous) && !StringComparer.Ordinal.Equals(previous, endpoint))
                    throw new ArgumentException("One credential reference cannot be assigned to different model endpoints.");
                references[model.ApiKeyEnvironment!] = endpoint;
            }
        }
    }
    public sealed class WorkerRequest
    {
        public Job Job { get; set; } = new Job();
        public ProjectProfile Profile { get; set; } = new ProjectProfile();
        public string RunDirectory { get; set; } = "";
    }
    public sealed class ServerConfig
    {
        public int Port { get; set; } = 18765;
        public List<ProjectProfile> Projects { get; set; } = new List<ProjectProfile>();
        public void Validate()
        {
            if (Port < 1024 || Port > 65535) throw new ArgumentException("Invalid local port.");
            if (Projects == null || Projects.Count > 32 || Projects.Any(p => p == null)) throw new ArgumentException("Maximum 32 configured projects.");
            foreach (var p in Projects) p.ValidateDefinition();
            if (Projects.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Projects.Count)
                throw new ArgumentException("Duplicate project identifier.");
            ProjectProfile.ValidateCredentialBindings(Projects.SelectMany(p => p.Connections()));
        }
    }
    public sealed class ConfigSnapshot
    {
        public string Revision { get; set; } = "";
        public ServerConfig Config { get; set; } = new ServerConfig();
    }
}
