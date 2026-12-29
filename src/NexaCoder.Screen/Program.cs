using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Screen
{
    /// <summary>
    /// Reads windows of other programs for NexaCoder: one JSON request per line on stdin, one JSON answer per line on stdout. A program
    /// of its own, because a window that hangs can hang whoever reads it; NexaCoder then stops this program and starts it again.
    /// It reads, and presses or fills in what it is told to ("work"). The end of stdin ends it.
    /// </summary>
    static class Program
    {
        static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        static int Main()
        {
            var utf8 = new UTF8Encoding(false);
            using var input = new StreamReader(Console.OpenStandardInput(), utf8);
            using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
            WindowPicture.UseRealPixels();
            using var reader = new WindowReader();
            string? line;
            while ((line = input.ReadLine()) is not null)
            {
                if (line.Trim().Length == 0) continue;
                output.WriteLine(Answer(reader, line).ToJsonString(Plain));
            }

            return 0;
        }

        static JsonObject Answer(WindowReader reader, string line)
        {
            JsonNode? id = null;
            try
            {
                var request = JsonNode.Parse(line)!.AsObject();
                id = request["id"]?.DeepClone();
                var asked = request["params"] as JsonObject ?? new JsonObject();
                JsonNode result = (string?)request["method"] switch
                {
                    "windows" => WindowList.Read(),
                    "read" => reader.Read(Handle(asked), (int?)asked["part"], (int?)asked["seconds"] ?? 15),
                    "table" => reader.Table(Handle(asked), (int?)asked["element"] ?? 0, (int?)asked["offset"] ?? 1, (int?)asked["limit"] ?? 30, (int?)asked["seconds"] ?? 15),
                    "work" => new WindowWorker(reader).Work(Handle(asked), asked["steps"] as JsonArray ?? new JsonArray(), (int?)asked["seconds"] ?? 20),
                    "look" => new WindowPicture(reader).Look(Handle(asked), (int?)asked["side"] ?? 0, (int?)asked["seconds"] ?? 15),
                    var other => throw new ScreenException($"unknown request '{other}'"),
                };
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
            }
            catch (Exception ex) when (ex is ScreenException or JsonException or InvalidOperationException or FormatException or COMException or UnauthorizedAccessException or TimeoutException or ArgumentException or NotSupportedException)
            {
                var text = ex is ScreenException ? ex.Message : $"Windows could not read it: {ex.Message} ({ex.GetType().Name})";
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = text } };
            }
        }

        static IntPtr Handle(JsonObject asked) => new((long?)asked["window"] ?? 0);
    }

    /// <summary>Something the model can be told in these words.</summary>
    sealed class ScreenException : Exception
    {
        public ScreenException(string message) : base(message) { }
    }
}
