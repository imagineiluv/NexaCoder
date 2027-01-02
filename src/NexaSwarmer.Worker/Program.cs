using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaSwarmer.Core;
namespace NexaSwarmer.Worker
{
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            if (args.Length != 2) return 2;
            try
            {
                var request = JsonSerializer.Deserialize<WorkerRequest>(File.ReadAllText(args[0]), JobStore.Json) ?? throw new InvalidDataException("Missing request.");
                request.Profile.Validate();
                if (request.Job.ProfileRevision != request.Profile.Revision()) throw new InvalidDataException("Profile revision mismatch.");
                var keyName = ProjectProfile.IsModelRole(request.Job.Stage) ? request.Profile.ModelFor(request.Job.Stage).ApiKeyEnvironment : null;
                var secret = string.IsNullOrEmpty(keyName) ? null : Environment.GetEnvironmentVariable(keyName);
                if (!string.IsNullOrEmpty(keyName) && string.IsNullOrEmpty(secret)) throw new InvalidOperationException("Selected role credential is unavailable.");
                // Clear credentials in this worker before it starts Git, test tools or loads Coder settings.
                foreach (var name in request.Profile.SecretReferences().Concat(new[] { "NEXACODER_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GLM_API_KEY", "ZHIPUAI_API_KEY" }).Distinct(StringComparer.OrdinalIgnoreCase))
                    Environment.SetEnvironmentVariable(name, null);
                var elapsed = Stopwatch.StartNew();
                using var progress = new ProgressObserver(request);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(request.Profile.StageTimeoutSeconds));
                var result = await new StageExecutor(request, timeout.Token, secret).RunAsync();
                result.ElapsedMilliseconds = elapsed.ElapsedMilliseconds;
                string output = Path.GetFullPath(args[1]);
                string temp = output + ".tmp";
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { JsonSerializer.Serialize(stream, result, JobStore.Json); stream.Flush(true); }
                File.Move(temp, output); return 0;
            }
            catch (Exception e)
            {
                // Avoid echoing model secrets, prompts or local source; operator can consult local artifacts.
                Console.Error.WriteLine("Swarm stage could not safely complete: " + e.GetType().Name);
                return 1;
            }
        }
    }
}
