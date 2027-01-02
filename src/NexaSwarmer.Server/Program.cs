using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaSwarmer.Core;
namespace NexaSwarmer.Server
{
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            if (args.Length != 0) return 2;
            string root = Path.GetFullPath(Environment.GetEnvironmentVariable("NEXASWARMER_DATA_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexaSwarmer"));
            Directory.CreateDirectory(root);
            try
            {
                using var store = new JobStore(Path.Combine(root, "jobs"));
                string configPath = Path.Combine(root, "server.json");
                if (!File.Exists(configPath)) File.WriteAllText(configPath, JsonSerializer.Serialize(new ServerConfig(), JobStore.Json));
                var config = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(configPath), JobStore.Json) ?? throw new InvalidDataException("Missing config.");
                string tokenPath = Path.Combine(root, "local.token");
                if (!File.Exists(tokenPath))
                {
                    var bytes = new byte[32]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
                    using var outFile = new FileStream(tokenPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var text = new StreamWriter(outFile); text.Write(Convert.ToBase64String(bytes));
                }
                string token = File.ReadAllText(tokenPath).Trim();
                var worker = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NexaSwarmer.Worker.exe");
                var coordinator = new Coordinator(store, config, root, worker);
                using var api = new Api(config.Port, token, store, coordinator);
                using var stop = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
                api.Start();
                var loop = coordinator.LoopAsync(stop.Token);
                var apiLoop = api.LoopAsync(stop.Token);
                await Task.WhenAny(loop, apiLoop);
                stop.Cancel();
                try { await Task.WhenAll(loop, apiLoop); } catch (OperationCanceledException) { }
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine("NexaSwarmer server unavailable: " + e.GetType().Name); return 1; }
        }
    }
}
