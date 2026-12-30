using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.Screen;

namespace NexaCoder.Tools
{
    /// <summary>
    /// Presses and fills in the controls of a window, without the mouse: a few steps at once, because a round with a slow model takes long,
    /// and back comes only what is different in the window afterwards.
    /// </summary>
    public sealed class ScreenActTool : ITool
    {
        public const string ToolName = "screen_act";

        /// <summary>
        /// What is done here would go past the rules for commands and files, or past the user: shells, the registry, Windows' own settings,
        /// passwords, and the programs that ask the user for leave.
        /// </summary>
        static readonly HashSet<string> NotHere = new(StringComparer.OrdinalIgnoreCase)
        {
            "cmd.exe", "powershell.exe", "powershell_ise.exe", "pwsh.exe", "WindowsTerminal.exe", "OpenConsole.exe", "conhost.exe", "bash.exe", "mintty.exe", "wsl.exe", "putty.exe",
            "regedit.exe", "mmc.exe", "Taskmgr.exe", "SystemSettings.exe", "SecHealthUI.exe", "control.exe", "consent.exe", "CredentialUIBroker.exe", "LogonUI.exe",
            "1Password.exe", "Bitwarden.exe", "KeePass.exe", "KeePassXC.exe", "Dashlane.exe", "LastPass.exe", "ProtonPass.exe",
            "claude.exe", "codex.exe", "nexacoder.exe", "nexacoder-desktop.exe",
        };

        readonly OpenWindows _windows;

        internal ScreenActTool(OpenWindows windows) => _windows = windows;

        public string Name => ToolName;

        public string Description =>
            "Work in an open window that screen_read has read: press buttons, fill in fields, choose in lists. Several steps at once are done in order until one fails. " +
            "Returns what is different in the window afterwards. The user is asked first.";

        public bool IsReadOnly => false;

        public JsonObject Parameters { get; } = Schema.Object(
            ("window", Schema.String("The window, as for screen_read"), true),
            ("steps", Schema.String($"One step per line, at most {ScreenSteps.Max}, with the numbers from the reading or a name in quotes: press 5 / press \"Save\" / type 4 = 302 / choose 9 = RCP-B / check 6 / uncheck 6 / open 12 / wait 2"), true));

        public string Summarize(ToolArgs args) => $"screen act {args.GetString("window")}: " + string.Join("; ", (args.GetString("steps") ?? "").Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0));

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            try
            {
                var steps = ScreenSteps.Parse(args.Raw["steps"]);
                var window = await _windows.FindAsync(args.RequireString("window"), context, cancellationToken);
                if (NotHere.Contains(window.Program))
                    return ToolResult.Error($"{window.Program} is not worked in: shells, settings, passwords and programs that ask the user for leave are the user's. Commands go through run_command.");
                if (window.Admin) return ToolResult.Error($"{window.Program} runs as administrator: Windows lets no other program work in it.");
                if (await OpenWindows.RefusedAsync(window, context, cancellationToken) is { } unread) return ToolResult.Error(unread);

                var before = _windows.LastOf(window);
                if (before is null && steps.Any(s => s.Element is not null)) return ToolResult.Error("Read the window first with screen_read: the numbers come from there.");
                if (steps.Any(s => s.At is not null) && !(context.Config.Llm.SeesImages && _windows.WasPictured(window)))
                    return ToolResult.Error("A place in percent is only for a model that has seen the picture of the window: call screen_look first, or press a number or a name.");
                steps = steps.Select(s => s.Element is int number ? s with { Known = Find(before!, number) ?? throw new ScreenException($"There is no number {number} in the last reading of this window.") } : s).ToList();
                if (steps.FirstOrDefault(s => (bool?)s.Known?["secret"] == true) is not null) return ToolResult.Error("That is a password field: only the user fills it in.");
                if (await RefusedAsync(window, steps, context, cancellationToken) is { } refused) return ToolResult.Error(refused);

                JsonObject found;
                try
                {
                    found = await _windows.AskAsync("work", new JsonObject { ["window"] = window.Handle, ["steps"] = new JsonArray(steps.Select(s => (JsonNode)s.ToJson()).ToArray()) }, cancellationToken) as JsonObject ?? new JsonObject();
                }
                catch (ScreenException ex) when (ex.Unanswered)
                {
                    _windows.Forget(window);
                    return ToolResult.Error(ex.Message + "\nSome of the steps, or all, may have been done all the same: read the window before you do any of them again.");
                }

                return Answer(window, steps, found, before, context);
            }
            catch (ScreenException ex)
            {
                return ToolResult.Error(ex.Message);
            }
        }

        static async Task<string?> RefusedAsync(OpenWindow window, List<ScreenStep> steps, ToolContext context, CancellationToken cancellationToken)
        {
            // What a stranger's window said may be behind this, and some buttons cannot be taken back: "Always" is not enough for either.
            bool every = steps.Any(s => s.Risky) || (context.Permissions.UntrustedInput && !OpenWindows.IsOwn(window, context));
            var preview = string.Join("\n", steps.Select((s, i) => $"{i + 1}. {s.Told}")) + (window.Path.Length > 0 ? "\n\n" + window.Path : "");
            var title = steps.Count == 1 ? $"In \"{OpenWindows.Cut(window.Title)}\" of {window.Program}: {steps[0].Told}" : $"Do {steps.Count} steps in \"{OpenWindows.Cut(window.Title)}\" of {window.Program}";
            var answer = await context.Permissions.RequestAsync(new PermissionRequest(PermissionEngine.ScreenActAction, window.Program, title, preview) { EveryTime = every }, cancellationToken);
            return answer.Allowed ? null : answer.Reason ?? "Not allowed.";
        }

        ToolResult Answer(OpenWindow window, List<ScreenStep> steps, JsonObject found, JsonArray? before, ToolContext context)
        {
            var done = (found["done"] as JsonArray ?? new JsonArray()).Select(d => (string?)d ?? "").ToList();
            var problem = (string?)found["problem"];
            var sb = new StringBuilder();
            for (int i = 0; i < done.Count && i < steps.Count; i++) sb.Append($"{i + 1}. {steps[i].Told}: {done[i]}\n");
            if (problem is not null && done.Count < steps.Count) sb.Append($"{done.Count + 1}. {steps[done.Count].Told}: NOT done. {problem}\n");
            int left = steps.Count - done.Count - 1;
            if (problem is not null && left > 0) sb.Append($"The other {(left == 1 ? "step was" : $"{left} steps were")} not done either.\n");
            bool failed = problem is not null && done.Count == 0;

            if ((bool?)found["closed"] == true)
            {
                _windows.Forget(window);
                sb.Append("The window is closed now. screen_windows lists the open ones.");
                return End();
            }

            var after = found["after"] as JsonObject ?? new JsonObject();
            var nodes = after["nodes"] as JsonArray ?? new JsonArray();

            // A busy program may not answer in time: then its controls are not gone, and their numbers still hold.
            bool whole = (bool?)after["cut"] != true && (nodes.Count > 0 || before is not { Count: > 0 });
            if (whole || (nodes.Count > 0 && (before is null || ScreenText.Controls(nodes) >= ScreenText.Controls(before)))) _windows.Remember(window, nodes);
            var room = OpenWindows.Room(context);
            var text = before is null ? ScreenText.Window(nodes, room) : ScreenText.Changes(before, nodes, room, whole);
            if (after["dialog"] is JsonObject dialog)
            {
                var title = (string?)dialog["title"] ?? "";
                sb.Append(ScreenText.Has(nodes, "window", title) ? $"In front of it is \"{title}\" now, which has to be answered first.\n" : $"In front of it is \"{title}\" now, which has to be answered first: read that window.\n");
            }

            if (text.Length > 0) sb.Append(before is null ? "The window now:\n" : "Different in the window now:\n").Append(OpenWindows.Told(window, text, context));
            else if (whole) sb.Append("Nothing is different in the window. If the program needs a moment, read it again.");
            if (!whole) sb.Append(text.Length > 0 ? "\n" : "").Append("Not all of the window could be read after this: it was too slow, or has too much. What else is different is not known, so read it again before the next step.");
            return End();

            ToolResult End() => failed ? ToolResult.Error(sb.ToString().TrimEnd()) : ToolResult.Ok(sb.ToString().TrimEnd());
        }

        static JsonObject? Find(JsonArray nodes, int number)
        {
            foreach (var node in nodes.OfType<JsonObject>())
            {
                if ((int?)node["n"] == number) return node;
                if (node["in"] is JsonArray inside && Find(inside, number) is { } found) return found;
            }

            return null;
        }
    }
}
