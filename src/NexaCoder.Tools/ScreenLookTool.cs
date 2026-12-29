using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.Screen;

namespace NexaCoder.Tools
{
    /// <summary>
    /// Looks at a window: what screen_read gives, the texts of the parts that a program draws itself (read with Windows' own text
    /// recognition, for models that see nothing), and for a model that sees pictures the picture with the numbers of the controls in it.
    /// </summary>
    public sealed class ScreenLookTool : ITool
    {
        public const string ToolName = "screen_look";

        readonly OpenWindows _windows;

        internal ScreenLookTool(OpenWindows windows) => _windows = windows;

        public string Name => ToolName;

        public string Description =>
            "Look at an open window: like screen_read, and also the parts that a program draws itself, such as charts and machine pictures. " +
            "A model that sees pictures gets the picture too, with the numbers drawn on the controls. For fields, lists and tables screen_read is shorter and exact.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(("window", Schema.String("The window, as for screen_read"), true));

        public string Summarize(ToolArgs args) => $"screen look {args.GetString("window")}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            try
            {
                var window = await _windows.FindAsync(args.RequireString("window"), context, cancellationToken);
                if (await OpenWindows.RefusedAsync(window, context, cancellationToken) is { } refused) return ToolResult.Error(refused);

                // Whether a model sees pictures may only be found out when there is one, and another model can describe it.
                var llm = context.Config.Llm;
                bool pictured = llm.SeesImages || !llm.KnowsSight || llm.VisionModel is not null;
                var found = await _windows.AskAsync("look", new JsonObject { ["window"] = window.Handle, ["side"] = pictured ? Side(context) : 0 }, cancellationToken) as JsonObject ?? new JsonObject();
                var nodes = found["nodes"] as JsonArray ?? new JsonArray();
                _windows.Remember(window, nodes);
                var sb = new StringBuilder("Window ").Append(OpenWindows.Line(window)).Append('\n');
                if (found["dialog"] is JsonObject dialog) sb.Append($"In front of it is \"{(string?)dialog["title"]}\", which has to be answered first: read that window.\n");
                sb.Append(OpenWindows.Told(window, ScreenText.Window(nodes, OpenWindows.Room(context)), context));
                if ((bool?)found["cut"] == true) sb.Append("\nIt is not all: the window has too much, or was too slow.");
                var result = ToolResult.Ok(sb.ToString());
                if ((string?)found["png"] is not { Length: > 0 } png) return result;
                _windows.Pictured(window);
                var picture = ImageFile.Read(Convert.FromBase64String(png), $"window \"{OpenWindows.Cut(window.Title)}\" of {window.Program}", Side(context), out _);
                picture.Kept = false;
                return result with { Picture = picture };
            }
            catch (Exception ex) when (ex is ScreenException or InvalidDataException or FormatException)
            {
                return ToolResult.Error(ex.Message);
            }
        }

        /// <summary>The longer side of a picture that takes no more than a sixth of the context window (a token per 28x28 pixels, 16:10).</summary>
        static int Side(ToolContext context) =>
            Math.Min(context.Config.Limits.ImageMaxSide, Math.Max(640, (int)Math.Sqrt(context.Config.Llm.ContextWindow / 6.0 * 28 * 28 * 1.6)));
    }
}
