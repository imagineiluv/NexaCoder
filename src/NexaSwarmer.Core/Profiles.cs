using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NexaSwarmer.Core
{
    public sealed class ProjectProfile
    {
        public string Id { get; set; } = "";
        public string Repository { get; set; } = "";
        public string GitExecutable { get; set; } = "";
        public string ModelEndpoint { get; set; } = "";
        public string Model { get; set; } = "";
        public string? ApiKeyEnvironment { get; set; }
        public string TestExecutable { get; set; } = "";
        public List<string> TestArguments { get; set; } = new List<string>();
        public bool AllowTrustedExecution { get; set; }
        public int StageTimeoutSeconds { get; set; } = 900;

        public void Validate()
        {
            if (!AllowTrustedExecution) throw new ArgumentException("Enable trusted project execution explicitly in the owner configuration.");
            if (string.IsNullOrWhiteSpace(Id) || Id.Length > 64 || Id.Any(c => !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '_' || c == '-')))
                throw new ArgumentException("Invalid project id.");
            if (!Path.IsPathRooted(Repository) || !Directory.Exists(Repository) || !Path.IsPathRooted(GitExecutable) || !File.Exists(GitExecutable) ||
                !Path.IsPathRooted(TestExecutable) || !File.Exists(TestExecutable))
                throw new ArgumentException("Repository and executable paths must be existing absolute local paths.");
            if (!Uri.TryCreate(ModelEndpoint, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https") ||
                    uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || string.IsNullOrWhiteSpace(Model))
                throw new ArgumentException("Explicit safe HTTP(S) model endpoint and model are required.");
            if (TestArguments == null || TestArguments.Count > 64 || TestArguments.Any(s => s == null || s.Length > 2000 || s.IndexOf('\0') >= 0) ||
                    TestArguments.Count(s => s.Contains("{trx}")) != 1)
                throw new ArgumentException("Exactly one test argument must point to the fresh {trx} evidence file.");
            if (StageTimeoutSeconds < 5 || StageTimeoutSeconds > 86400) throw new ArgumentException("Stage timeout must be 5–86400 seconds.");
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
    }
}
