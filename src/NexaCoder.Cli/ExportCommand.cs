using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;

namespace NexaCoder.Cli
{
    /// <summary>"nexacoder export-trajectories": writes what the model did in finished requests as training data, one JSON object per line.</summary>
    internal static class ExportCommand
    {
        /// <summary>Where eval keeps the transcripts of the runs that passed, next to its reports.</summary>
        public const string EvalFolder = "trajectories";

        static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static int Run(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var folders = options.Arguments.Count > 0
                ? options.Arguments.Select(Path.GetFullPath).ToList()
                : new List<string> { SessionStore.ForRepository(root, create: false).Folder, Path.Combine(root, "evals", "results", EvalFolder) };
            if (options.Arguments.Count > 0 && folders.FirstOrDefault(f => !Directory.Exists(f)) is { } missing) throw new ArgumentException($"Folder not found: {missing}");

            var target = options.Out is { } given ? Path.GetFullPath(given) : Path.Combine(StateDirectory.Ensure(root), "trajectories.jsonl");
            var (all, chosen) = Export(folders, options.Passed, target);
            Console.WriteLine($"{chosen} of {all} finished requests written to {target}");
            if (all == 0) Console.WriteLine("Only sessions of this version or later can be exported: older transcripts do not say where a request ends.");
            else if (options.Passed) Console.WriteLine("Left out: requests without a passed build, test, goal or eval check after the last change, and undone, unfinished or summarized ones.");
            if (chosen > 0) Console.WriteLine("The file holds your source code and requests: treat it like the repository.");
            return chosen > 0 ? 0 : 1;
        }

        internal static (int All, int Chosen) Export(IEnumerable<string> folders, bool passedOnly, string target)
        {
            int all = 0, chosen = 0;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var files = folders.Where(Directory.Exists).SelectMany(f => Directory.GetFiles(f, "*.jsonl"))
                .Where(f => !PathUtil.Comparer.Equals(f, target)).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToList();
            using var writer = new StreamWriter(target, append: false, new UTF8Encoding(false)) { NewLine = "\n" };
            foreach (var t in files.SelectMany(Trajectories.Read))
            {
                all++;
                if (!(passedOnly ? t.Passed : t.Usable)) continue;
                chosen++;
                writer.WriteLine(t.ToJson().ToJsonString(Json));
            }

            return (all, chosen);
        }
    }
}
