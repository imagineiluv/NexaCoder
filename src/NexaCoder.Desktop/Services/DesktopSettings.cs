using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using NexaCoder.Core.Config;

namespace NexaCoder.Desktop.Services
{
    /// <summary>What the desktop app remembers between runs: recent folders, layout and the editor. ~/.nexacoder/desktop.txt, key=value lines.</summary>
    public sealed class DesktopSettings
    {
        const int MaxRecent = 10;

        public static string DefaultPath => Path.Combine(Path.GetDirectoryName(NexaConfig.UserConfigPath)!, "desktop.txt");

        /// <summary>Most recently opened first.</summary>
        public List<string> RecentFolders { get; } = new();

        public bool ShowSidebar { get; set; } = true;

        public string? LastFolder => RecentFolders.FirstOrDefault();

        /// <summary>The window's last size and place (left, top, width, height, in device-independent pixels), or null.</summary>
        public double[]? WindowBounds { get; set; }

        public bool Maximized { get; set; }

        /// <summary>Text size: 1 = normal; ctrl+= and ctrl+- change it.</summary>
        public double Zoom { get; set; } = 1.0;

        /// <summary>
        /// What opens files at a line (/editor): "auto", "vs", "vs2019", "code", "notepad++", "system" or a command with {file}.
        /// Kept here, per user, and never read from a repository: it names a program to run.
        /// </summary>
        public string Editor { get; set; } = EditorLauncher.Automatic;

        /// <summary>The longest reply typed for a model (/output, the sidebar), by model name; a model without one follows the settings files.</summary>
        public Dictionary<string, int> OutputLimits { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Models that read a test picture, though neither the settings nor their name say that they see any.</summary>
        public HashSet<string> SeeingModels { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static DesktopSettings Load(string path)
        {
            var settings = new DesktopSettings();
            try
            {
                if (!File.Exists(path)) return settings;
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line.Substring(0, eq).Trim();
                    var value = line.Substring(eq + 1).Trim();
                    switch (key)
                    {
                        case "recent" when value.Length > 0 && settings.RecentFolders.Count < MaxRecent:
                            if (!settings.RecentFolders.Contains(value, StringComparer.OrdinalIgnoreCase)) settings.RecentFolders.Add(value);
                            break;
                        case "sidebar":
                            settings.ShowSidebar = !value.Equals("false", StringComparison.OrdinalIgnoreCase);
                            break;
                        case "window":
                            var parts = value.Split(',').Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN).ToArray();
                            if (parts.Length == 4 && parts.All(p => !double.IsNaN(p) && !double.IsInfinity(p)) && parts[2] >= 200 && parts[3] >= 200) settings.WindowBounds = parts;
                            break;
                        case "maximized":
                            settings.Maximized = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                            break;
                        case "editor" when value.Length > 0:
                            settings.Editor = value;
                            break;
                        // "8192 qwen3-8b": the number first, a model's name can hold anything.
                        case "output" when value.IndexOf(' ') is > 0 and var space && int.TryParse(value.Substring(0, space), NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) && tokens > 0:
                            settings.OutputLimits[value.Substring(space + 1).Trim()] = tokens;
                            break;
                        case "sees" when value.Length > 0:
                            settings.SeeingModels.Add(value);
                            break;
                        case "zoom" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var zoom):
                            settings.Zoom = ClampZoom(zoom);
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable: start with the defaults.
            }

            return settings;
        }

        /// <summary>Writes the settings; a failure only means they are not remembered.</summary>
        public void Save(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var sb = new StringBuilder("# NexaCoder desktop: recent folders (newest first), layout and the editor (/editor).\n");
                foreach (var folder in RecentFolders) sb.Append("recent=").Append(folder).Append('\n');
                sb.Append("sidebar=").Append(ShowSidebar ? "true" : "false").Append('\n');
                if (WindowBounds is { Length: 4 } b)
                {
                    sb.Append("window=").Append(string.Join(",", b.Select(v => Math.Round(v).ToString(CultureInfo.InvariantCulture)))).Append('\n');
                }

                sb.Append("maximized=").Append(Maximized ? "true" : "false").Append('\n');
                sb.Append("zoom=").Append(Zoom.ToString("0.##", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("editor=").Append(Editor.Replace("\r", "").Replace("\n", " ")).Append('\n');
                foreach (var limit in OutputLimits) sb.Append("output=").Append(limit.Value.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(limit.Key.Replace("\r", "").Replace("\n", " ")).Append('\n');
                foreach (var model in SeeingModels) sb.Append("sees=").Append(model.Replace("\r", "").Replace("\n", " ")).Append('\n');
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        /// <summary>Moves <paramref name="folder"/> to the front of the recent folders.</summary>
        public void Remember(string folder)
        {
            RecentFolders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
            RecentFolders.Insert(0, folder);
            if (RecentFolders.Count > MaxRecent) RecentFolders.RemoveRange(MaxRecent, RecentFolders.Count - MaxRecent);
        }

        public void Forget(string folder) => RecentFolders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));

        public static double ClampZoom(double zoom) => Math.Round(Math.Max(0.7, Math.Min(2.0, zoom)), 2);
    }
}
