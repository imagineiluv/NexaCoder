using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    public sealed class RoleGuidance
    {
        public string? DisplayName { get; set; }
        public string? Guidance { get; set; }
    }

    public sealed class ModelProbeRequest
    {
        public string ProjectId { get; set; } = "";
        public string Revision { get; set; } = "";
        public Stage Role { get; set; }
    }
    public sealed class ModelProbeResult
    {
        public string Status { get; set; } = "";
        public int? HttpStatus { get; set; }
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
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TestLane>? TestLanes { get; set; }
        public bool AllowTrustedExecution { get; set; }
        public int StageTimeoutSeconds { get; set; } = 900;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TeamName { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<Stage, RoleGuidance>? RoleGuidance { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? ProtectedTestPaths { get; set; }

        static string CanonicalScope(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 240 ||
                path.Any(c => char.IsControl(c) || ":*?~<>|".IndexOf(c) >= 0) ||
                path.Replace('\\', '/').Split('/').Any(p => p.Length == 0 || p == "." || p == ".." ||
                    p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal)))
                throw new ArgumentException("Use relative test file or directory paths without wildcards.");
            return path.Replace('\\', '/');
        }
        static bool Within(string canonical, string scope) =>
            canonical.Equals(scope, StringComparison.OrdinalIgnoreCase) || canonical.StartsWith(scope + "/", StringComparison.OrdinalIgnoreCase);
        public void ValidateTestProtection()
        {
            if (ProtectedTestPaths == null || ProtectedTestPaths.Count == 0)
                throw new ArgumentException("Configure at least one independent test file or directory before submitting a job.");
            ValidateProtectionDefinition();
        }
        void ValidateProtectionDefinition()
        {
            if (ProtectedTestPaths == null) return;
            if (ProtectedTestPaths.Count > 64 || ProtectedTestPaths.Select(CanonicalScope).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ProtectedTestPaths.Count)
                throw new ArgumentException("Maximum 64 unique protected test paths.");
        }
        public bool IsProtectedTestPath(string path)
        {
            var canonical = CanonicalScope(path);
            if (ProtectedTestPaths != null && ProtectedTestPaths.Any(p => Within(canonical, CanonicalScope(p)))) return true;
            var parts = canonical.Split('/');
            var name = parts.Last();
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            // Protect build/test configuration in addition to owner-selected test scope.
            return parts.Any(x => new[] { "test", "tests", "testing", "spec", "specs", "__tests__", "bin", "obj" }.Contains(x, StringComparer.OrdinalIgnoreCase)) ||
                stem.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("Test", StringComparison.OrdinalIgnoreCase) ||
                new[] { ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".props", ".targets", ".runsettings", ".testsettings", ".config" }.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
                new[] { "global.json", "packages.lock.json", "package.json", "package-lock.json", "pom.xml", "build.gradle", "settings.gradle", "pytest.ini", "conftest.py", "Makefile", "CMakeLists.txt" }.Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        public void RequireTrackedTestScope(IEnumerable<string> trackedPaths)
        {
            ValidateTestProtection();
            var paths = trackedPaths.Select(CanonicalScope).ToArray();
            if (ProtectedTestPaths!.Any(p => !paths.Any(path => Within(path, CanonicalScope(p)))))
                throw new InvalidOperationException("Each protected test path must match a tracked baseline file or directory.");
        }
        public void RequireUnchangedTestScope(IEnumerable<string> changedPaths)
        {
            ValidateTestProtection();
            if (changedPaths.Any(IsProtectedTestPath)) throw new InvalidOperationException("Protected test or build configuration changed; verification refused.");
        }

        public RoleGuidance GuidanceFor(Stage role)
        {
            if (!IsModelRole(role)) throw new ArgumentException("Invalid model role.");
            return RoleGuidance != null && RoleGuidance.TryGetValue(role, out var info)
                ? new RoleGuidance { DisplayName = info.DisplayName, Guidance = info.Guidance } : new RoleGuidance();
        }
        public Stage[] MissingCredentialRoles(Func<string, string?> lookup) =>
            new[] { Stage.Plan, Stage.QaPlan, Stage.Develop, Stage.Review }
                .Where(stage => stage != Stage.QaPlan || EnableQaPlan)
                .Where(stage =>
                {
                    var key = ModelFor(stage).ApiKeyEnvironment;
                    return !string.IsNullOrEmpty(key) && string.IsNullOrWhiteSpace(lookup(key!));
                }).ToArray();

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
            if (TeamName != null && (TeamName.Length > 100 || string.IsNullOrWhiteSpace(TeamName) || TeamName.Any(char.IsControl)))
                throw new ArgumentException("Invalid team name.");
            if (RoleGuidance != null && RoleGuidance.Any(r => !IsModelRole(r.Key) || r.Value == null ||
                (r.Value.DisplayName != null && (r.Value.DisplayName.Length > 100 || string.IsNullOrWhiteSpace(r.Value.DisplayName) || r.Value.DisplayName.Any(char.IsControl))) ||
                (r.Value.Guidance != null && (r.Value.Guidance.Length > 2000 || r.Value.Guidance.Any(c => char.IsControl(c) && c != '\r' && c != '\n' && c != '\t')))))
                throw new ArgumentException("Invalid role guidance; only existing model roles are configurable.");
            ValidateProtectionDefinition();
            ValidateCredentialBindings(Connections());
            if (TestArguments == null || TestArguments.Count > 64 || TestArguments.Any(s => s == null || s.Length > 2000 || s.IndexOf('\0') >= 0) ||
                TestArguments.Sum(s => Regex.Matches(s, Regex.Escape("{trx}")).Count) != 1)
                throw new ArgumentException("Exactly one {trx} placeholder is required for the fresh evidence file.");
            if (TestLanes != null) TestEvidence.ValidateLanes(TestLanes);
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
