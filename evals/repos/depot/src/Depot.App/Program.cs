using System;
using System.IO;
using Depot.Core;

namespace Depot.App
{
    internal static class Program
    {
        static int Main(string[] args)
        {
            var settings = new Settings();
            var file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "depot.ini");
            if (File.Exists(file))
            {
                using var reader = File.OpenText(file);
                settings.Load(reader);
            }

            var host = new DepotHost(new SystemClock(), settings);
            SampleData.Fill(host);
            var commands = new Commands(host, Console.Out);
            if (args.Length > 0)
            {
                commands.Run(string.Join(" ", args));
                return 0;
            }

            while (Console.ReadLine() is { } line && commands.Run(line)) { }
            return 0;
        }
    }
}
