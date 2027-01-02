using System;
using System.IO;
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
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(request.Profile.StageTimeoutSeconds));
                var result = await new StageExecutor(request, timeout.Token).RunAsync();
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
