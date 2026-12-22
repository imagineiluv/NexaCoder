using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Cli
{
    /// <summary>
    /// One folder of evals/tasks. task.json holds the request and the checks; the folder may also hold
    /// repo/ (files laid over the base repository, or the whole repository when there is no base),
    /// hidden/ (tests added only when grading, so the model never sees them), solution/ (a reference
    /// solution for "eval --check-tasks") and the mutants that testFails checks name.
    /// </summary>
    internal sealed class EvalTask
    {
        public const double DefaultTimeoutMinutes = 15;

        EvalTask(string dir, JsonObject json)
        {
            Dir = dir;
            Name = Path.GetFileName(dir);
            Prompt = json["prompt"]?.ToString() is { Length: > 0 } prompt ? prompt : throw new ArgumentException($"{Name}: task.json has no prompt.");
            Category = json["category"]?.ToString() is { Length: > 0 } category ? category : "other";
            Checks = json["checks"] as JsonArray ?? new JsonArray();
            ReferenceAnswer = json["referenceAnswer"]?.ToString();
            if (json["maxSteps"] is JsonValue ms && ms.TryGetValue<int>(out var maxSteps)) MaxSteps = maxSteps;
            if (json["verify"] is JsonValue v && v.TryGetValue<string>(out var verify)) Verify = verify;
            TimeoutMinutes = json["timeoutMinutes"] is JsonValue t && t.TryGetValue<double>(out var minutes) && minutes > 0 ? minutes : DefaultTimeoutMinutes;

            if (json["base"]?.ToString() is { Length: > 0 } name)
            {
                // "shop" is evals/repos/shop next to the tasks folder; a path is relative to the task folder.
                var path = name.IndexOfAny(new[] { '/', '\\' }) >= 0
                    ? Path.Combine(dir, name)
                    : Path.Combine(Path.GetDirectoryName(dir)!, "..", "repos", name);
                BaseDir = Path.GetFullPath(path);
                if (!Directory.Exists(BaseDir)) throw new ArgumentException($"{Name}: base repository not found: {BaseDir}");
            }
            else if (!Directory.Exists(RepoDir))
            {
                throw new ArgumentException($"{Name}: the task has neither a base nor a repo/ folder.");
            }
        }

        public string Name { get; }
        public string Dir { get; }
        public string Prompt { get; }
        public string Category { get; }
        public JsonArray Checks { get; }
        public string? ReferenceAnswer { get; }
        public int? MaxSteps { get; }
        public string? Verify { get; }
        public double TimeoutMinutes { get; }
        public string? BaseDir { get; }

        public string RepoDir => Path.Combine(Dir, "repo");
        public string HiddenDir => Path.Combine(Dir, "hidden");
        public string SolutionDir => Path.Combine(Dir, "solution");

        /// <summary>True when grading builds or runs tests (needs MSBuild, and vstest for tests).</summary>
        public bool NeedsBuild => Checks.OfType<JsonObject>().Any(c => c["type"]?.ToString() is "build" or "test" or "testFails");

        /// <summary>
        /// The checks of the task as a goal: the build, and the repository's own tests when tests are graded. The hidden tests are
        /// only for grading. None for a task without either, such as a question.
        /// </summary>
        public IReadOnlyList<string> GoalChecks => new[] { "build", "test" }.Where(t => Checks.OfType<JsonObject>().Any(c => c["type"]?.ToString() == t)).ToList();

        public static EvalTask Load(string dir)
        {
            var file = Path.Combine(dir, "task.json");
            var node = JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return new EvalTask(Path.GetFullPath(dir), node as JsonObject ?? throw new ArgumentException($"{file} is not a JSON object."));
        }

        /// <summary>The task folders under <paramref name="tasksDir"/> whose name contains <paramref name="filter"/>, by name.</summary>
        public static List<EvalTask> LoadAll(string tasksDir, string? filter) =>
            Directory.GetDirectories(tasksDir)
                .Where(d => File.Exists(Path.Combine(d, "task.json")))
                .Where(d => filter is null || Path.GetFileName(d).Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d, StringComparer.Ordinal)
                .Select(Load)
                .ToList();

        /// <summary>Writes the starting files to <paramref name="work"/>: the base repository, then repo/ over it.</summary>
        public void Prepare(string work)
        {
            Directory.CreateDirectory(work);
            if (BaseDir is not null) CopyDirectory(BaseDir, work);
            if (Directory.Exists(RepoDir)) CopyDirectory(RepoDir, work);
        }

        /// <summary>Copies every file of <paramref name="source"/> into <paramref name="destination"/>, replacing files that exist, dated now.</summary>
        public static List<string> CopyDirectory(string source, string destination)
        {
            if (!Directory.Exists(source)) throw new ArgumentException($"Folder not found: {source}");
            var copied = new List<string>();
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                var relative = Compat.GetRelativePath(source, file);
                var target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);

                // Newer than any build output, or an incremental build would keep using the old compiled code.
                File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
                copied.Add(target);
            }

            return copied;
        }
    }
}
