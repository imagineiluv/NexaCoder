using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;

namespace NexaCoder.Desktop.Services
{
    public enum EditorKind
    {
        VisualStudio,
        VsCode,
        NotepadPlusPlus,
    }

    /// <summary>An editor found on this PC.</summary>
    public sealed class EditorInfo
    {
        public EditorInfo(EditorKind kind, string id, string name, string program, int version = 0)
        {
            Kind = kind;
            Id = id;
            Name = name;
            Program = program;
            Version = version;
        }

        public EditorKind Kind { get; }

        /// <summary>What /editor and desktop.txt call it: "vs2019", "code", "notepad++".</summary>
        public string Id { get; }

        /// <summary>"Visual Studio 2019 Professional".</summary>
        public string Name { get; }

        public string Program { get; }

        /// <summary>Visual Studio's major version (16 for 2019); 0 for the other editors.</summary>
        public int Version { get; }
    }

    /// <summary>Why a file could not be opened, in words for the conversation.</summary>
    public sealed class EditorException : Exception
    {
        public EditorException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Opens a file at a line in the editor chosen with /editor: Visual Studio (a running instance through its automation
    /// object, else a new one), Visual Studio Code, Notepad++, the app Windows uses for the file type, or a command with {file}.
    /// The choice lives in desktop.txt, never in a repository's settings: it names a program to run.
    /// </summary>
    public sealed class EditorLauncher
    {
        public const string Automatic = "auto";
        public const string AnyVisualStudio = "vs";
        public const string WindowsDefault = "system";

        // A running Visual Studio that does not answer within this long is busy (a dialog is open, a build runs).
        static readonly TimeSpan RunningPatience = TimeSpan.FromSeconds(15);

        // One we started may still be loading its solution.
        static readonly TimeSpan StartupPatience = TimeSpan.FromMinutes(3);

        readonly Lazy<Task<IReadOnlyList<EditorInfo>>> _installed;

        public EditorLauncher(Func<Task<IReadOnlyList<EditorInfo>>>? detect = null)
        {
            var find = detect ?? DetectAsync;
            _installed = new Lazy<Task<IReadOnlyList<EditorInfo>>>(() => Task.Run(find));
        }

        /// <summary>The editors on this PC, looked for once and off the UI thread: Visual Studio newest first, then the others.</summary>
        public Task<IReadOnlyList<EditorInfo>> InstalledAsync() => _installed.Value;

        /// <summary>
        /// Opens <paramref name="file"/> (a full path) at <paramref name="line"/> (0: anywhere) with <paramref name="choice"/>
        /// and returns the name of the editor that has it. <paramref name="root"/> is the project folder and
        /// <paramref name="solution"/> the solution to start Visual Studio with (or null). <paramref name="progress"/> hears about
        /// slow steps, on a worker thread. Throws <see cref="EditorException"/> when it cannot.
        /// </summary>
        public async Task<string> OpenAsync(
            string? choice, string file, int line, string? root, string? solution, Action<string>? progress, CancellationToken cancellationToken)
        {
            choice = string.IsNullOrWhiteSpace(choice) ? Automatic : choice!.Trim();
            line = Math.Max(0, line);
            if (root is not null && !PathUtil.IsUnder(root, file)) root = null;

            if (IsCommand(choice))
            {
                var (program, arguments) = ExpandCommand(choice, file, line, root);
                Start(program, arguments, file);
                return Path.GetFileNameWithoutExtension(program) + " (/editor command)";
            }

            if (choice.Equals(WindowsDefault, StringComparison.OrdinalIgnoreCase))
            {
                OpenWithWindows(file);
                return "the app Windows uses for this file type";
            }

            var installed = await InstalledAsync().ConfigureAwait(false);
            if (choice.Equals(Automatic, StringComparison.OrdinalIgnoreCase))
            {
                return await Task.Run(() => OpenAutomatically(installed, file, line, root, solution, progress, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }

            var editor = installed.FirstOrDefault(e => e.Id.Equals(choice, StringComparison.OrdinalIgnoreCase));
            if (choice.Equals(AnyVisualStudio, StringComparison.OrdinalIgnoreCase) || editor is { Kind: EditorKind.VisualStudio })
            {
                var version = editor?.Version ?? 0;
                return await Task.Run(() => OpenInVisualStudio(installed, version, file, line, root, solution, progress, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (editor is null) throw new EditorException($"The editor '{choice}' (from /editor) is not on this PC. /editor chooses another.");
            Launch(editor, file, line, root);
            return editor.Name;
        }

        // A Visual Studio that has this project open (the user works there), else VS Code, else Visual Studio, Notepad++, Windows.
        static string OpenAutomatically(
            IReadOnlyList<EditorInfo> installed, string file, int line, string? root, string? solution, Action<string>? progress, CancellationToken cancellationToken)
        {
            var running = VisualStudioAutomation.Running();
            try
            {
                if (VisualStudioAutomation.Best(running, file, root, minimumScore: 1, TimeSpan.FromSeconds(3)) is { } vs)
                {
                    OpenIn(vs, file, line, RunningPatience);
                    return VisualStudioName(vs.Version);
                }
            }
            finally
            {
                foreach (var vs in running) vs.Dispose();
            }

            if (installed.FirstOrDefault(e => e.Kind == EditorKind.VsCode) is { } code)
            {
                Launch(code, file, line, root);
                return code.Name;
            }

            if (installed.Any(e => e.Kind == EditorKind.VisualStudio) || running.Count > 0)
            {
                return OpenInVisualStudio(installed, 0, file, line, root, solution, progress, cancellationToken);
            }

            if (installed.FirstOrDefault(e => e.Kind == EditorKind.NotepadPlusPlus) is { } notepad)
            {
                Launch(notepad, file, line, root);
                return notepad.Name;
            }

            OpenWithWindows(file);
            return "the app Windows uses for this file type";
        }

        /// <summary>In a running Visual Studio of <paramref name="version"/> (0: any), the one with the file's solution first; else a new one.</summary>
        static string OpenInVisualStudio(
            IReadOnlyList<EditorInfo> installed, int version, string file, int line, string? root, string? solution, Action<string>? progress,
            CancellationToken cancellationToken)
        {
            var running = VisualStudioAutomation.Running();
            try
            {
                var candidates = running.Where(vs => version == 0 || vs.Version == version).ToList();
                if (VisualStudioAutomation.Best(candidates, file, root, minimumScore: 0, TimeSpan.FromSeconds(3)) is { } vs)
                {
                    OpenIn(vs, file, line, RunningPatience);
                    return VisualStudioName(vs.Version);
                }
            }
            finally
            {
                foreach (var vs in running) vs.Dispose();
            }

            var program = installed.FirstOrDefault(e => e.Kind == EditorKind.VisualStudio && (version == 0 || e.Version == version))
                ?? throw new EditorException(
                    (version == 0 ? "Visual Studio" : VisualStudioName(version)) + " is not on this PC. /editor chooses another editor.");

            progress?.Invoke($"Starting {program.Name} for {Path.GetFileName(file)}; this can take a minute.");
            int processId = Start(program.Program, Quote(solution ?? file), file);
            var started = VisualStudioAutomation.WaitFor(processId, StartupPatience, cancellationToken)
                ?? throw new EditorException($"{program.Name} started but did not answer in time; open {Path.GetFileName(file)} there yourself.");
            using (started) OpenIn(started, file, line, StartupPatience);
            return program.Name;
        }

        static void OpenIn(VisualStudioAutomation.Instance vs, string file, int line, TimeSpan patience)
        {
            try
            {
                VisualStudioAutomation.Open(vs, file, line, patience);
            }
            catch (Exception ex) when (ex is COMException or TargetInvocationException or InvalidComObjectException or MissingMemberException)
            {
                var inner = ex is TargetInvocationException { InnerException: { } cause } ? cause : ex;
                var busy = VisualStudioAutomation.IsBusy(ex);
                throw new EditorException(busy
                    ? $"{VisualStudioName(vs.Version)} did not answer (is a dialog open there?). Try again, or /editor chooses another editor."
                    : $"{VisualStudioName(vs.Version)} could not open {Path.GetFileName(file)}: {inner.Message}");
            }
        }

        static void Launch(EditorInfo editor, string file, int line, string? root) => Start(editor.Program, Arguments(editor.Kind, file, line, root), file);

        /// <summary>The command line for VS Code (the project folder, then -g file:line) and Notepad++ (-n line).</summary>
        internal static string Arguments(EditorKind kind, string file, int line, string? root)
        {
            switch (kind)
            {
                case EditorKind.VsCode:
                    // With the folder, VS Code uses (or opens) the window that has the project.
                    var folder = root is null ? "" : Quote(root) + " ";
                    return line > 0 ? folder + "-g " + Quote(file + ":" + line.ToString(CultureInfo.InvariantCulture)) : folder + Quote(file);
                case EditorKind.NotepadPlusPlus:
                    return (line > 0 ? "-n" + line.ToString(CultureInfo.InvariantCulture) + " " : "") + Quote(file);
                default:
                    return Quote(file);
            }
        }

        // ---- /editor commands -----------------------------------------------------------

        /// <summary>An /editor command line rather than an editor's name: it has {file} in it.</summary>
        public static bool IsCommand(string choice) => choice.IndexOf("{file}", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Splits an /editor command into the program and its arguments and fills in {file}, {line} and {folder}.
        /// A path gets quotes unless it already stands inside them; a Windows path cannot hold a quote, so it cannot end them.
        /// </summary>
        public static (string Program, string Arguments) ExpandCommand(string command, string file, int line, string? folder)
        {
            command = command.Trim();
            string program, rest;
            if (command.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = command.IndexOf('"', 1);
                if (end < 0) throw new EditorException("The /editor command opens a quote and does not close it.");
                program = command.Substring(1, end - 1);
                rest = command.Substring(end + 1);
            }
            else
            {
                int space = command.IndexOfAny(new[] { ' ', '\t' });
                program = space < 0 ? command : command.Substring(0, space);
                rest = space < 0 ? "" : command.Substring(space);
            }

            if (program.Length == 0 || IsCommand(program)) throw new EditorException("The /editor command must start with the program to run.");

            var arguments = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < rest.Length; i++)
            {
                char c = rest[i];
                if (c == '"') quoted = !quoted;
                if (c == '{' && rest.IndexOf('}', i) is var close && close > i)
                {
                    var value = rest.Substring(i + 1, close - i - 1).ToLowerInvariant() switch
                    {
                        "file" => quoted ? file : Quote(file),
                        "folder" => folder is null ? "" : quoted ? folder : Quote(folder),
                        "line" => Math.Max(1, line).ToString(CultureInfo.InvariantCulture),
                        _ => null,
                    };
                    if (value is not null)
                    {
                        arguments.Append(value);
                        i = close;
                        continue;
                    }
                }

                arguments.Append(c);
            }

            return (program, arguments.ToString().Trim());
        }

        /// <summary>
        /// What /editor <paramref name="input"/> means: auto, vs, an editor found here, system, or a command with {file}.
        /// Null, with <paramref name="problem"/>, when it means none of them.
        /// </summary>
        public static string? Resolve(string input, IReadOnlyList<EditorInfo> installed, out string? problem)
        {
            problem = null;
            input = input.Trim();
            if (IsCommand(input)) return input;

            var key = Squash(input);
            switch (key)
            {
                case "auto":
                case "automatic":
                    return Automatic;
                case "system":
                case "windows":
                case "default":
                    return WindowsDefault;
                case "vs":
                case "visualstudio":
                case "devenv":
                    return AnyVisualStudio;
                case "vscode":
                case "visualstudiocode":
                    key = "code";
                    break;
                case "npp":
                case "notepadplusplus":
                    key = "notepad++";
                    break;
            }

            // "vs2019", "2019", "Visual Studio 2019 Professional", then the start of a name ("notepad", "visual studio 2022").
            var match = installed.FirstOrDefault(e => Squash(e.Id) == key || Squash(e.Name) == key || e.Id == "vs" + key)
                        ?? (key.Length >= 3 ? installed.FirstOrDefault(e => Squash(e.Name).StartsWith(key, StringComparison.Ordinal)) : null);
            if (match is not null) return match.Id;

            var names = new[] { Automatic, AnyVisualStudio }.Concat(installed.Select(e => e.Id)).Concat(new[] { WindowsDefault });
            problem = $"No editor called '{input}' here. Choose one of: {string.Join(", ", names)}; " +
                      "or give a command with {file} (and {line}), e.g. /editor \"C:\\Tools\\editor.exe\" --line {line} {file}";
            return null;
        }

        /// <summary>The choice in words: "Visual Studio Code", "automatic (...)".</summary>
        public static string Describe(string? choice, IReadOnlyList<EditorInfo> installed)
        {
            choice = string.IsNullOrWhiteSpace(choice) ? Automatic : choice!.Trim();
            if (IsCommand(choice)) return "the command " + choice;
            if (choice.Equals(Automatic, StringComparison.OrdinalIgnoreCase))
            {
                return "automatic (a Visual Studio that has this project open, else Visual Studio Code, else Visual Studio, Notepad++ or the Windows default)";
            }

            if (choice.Equals(AnyVisualStudio, StringComparison.OrdinalIgnoreCase)) return "Visual Studio (a running one, else the newest)";
            if (choice.Equals(WindowsDefault, StringComparison.OrdinalIgnoreCase)) return "the app Windows uses for the file type (it does not go to the line)";
            return installed.FirstOrDefault(e => e.Id.Equals(choice, StringComparison.OrdinalIgnoreCase))?.Name ?? choice;
        }

        static string Squash(string text) =>
            new string(text.ToLowerInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '_' && c != '.').ToArray());

        // ---- detection ------------------------------------------------------------------

        /// <summary>Visual Studio (vswhere, then the usual folders), Visual Studio Code and Notepad++.</summary>
        public static async Task<IReadOnlyList<EditorInfo>> DetectAsync()
        {
            var found = new List<EditorInfo>();
            if (!Compat.IsWindows) return found;

            var studios = new List<EditorInfo>();
            foreach (var devenv in await VisualStudioProgramsAsync().ConfigureAwait(false))
            {
                int version = MajorVersion(devenv);
                var id = VisualStudioId(version);
                if (studios.Any(e => e.Id == id)) continue;
                studios.Add(new EditorInfo(EditorKind.VisualStudio, id, VisualStudioName(devenv, version), devenv, version));
            }

            found.AddRange(studios.OrderByDescending(e => e.Version));
            if (FindVsCode() is { } code) found.Add(new EditorInfo(EditorKind.VsCode, "code", "Visual Studio Code", code));
            if (FindNotepadPlusPlus() is { } notepad) found.Add(new EditorInfo(EditorKind.NotepadPlusPlus, "notepad++", "Notepad++", notepad));
            return found;
        }

        static async Task<List<string>> VisualStudioProgramsAsync()
        {
            var found = new List<string>();
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var vswhere = Path.Combine(programFilesX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (File.Exists(vswhere))
            {
                try
                {
                    var result = await ProcessRunner.RunAsync(
                        vswhere, "-all -prerelease -property productPath", Path.GetTempPath(), TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false);
                    found.AddRange(result.Lines.Select(l => l.Trim())
                        .Where(l => l.EndsWith("devenv.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(l)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
                {
                    // vswhere could not run: the usual folders below still find most installations.
                }
            }

            foreach (var version in new[] { "18", "2022", "2019", "2017" })
            {
                foreach (var edition in new[] { "Enterprise", "Professional", "Community", "Insiders", "Preview" })
                {
                    foreach (var baseDir in new[] { programFiles, programFilesX86 }.Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var devenv = Path.Combine(baseDir, "Microsoft Visual Studio", version, edition, "Common7", "IDE", "devenv.exe");
                        if (File.Exists(devenv) && !found.Contains(devenv, StringComparer.OrdinalIgnoreCase)) found.Add(devenv);
                    }
                }
            }

            return found;
        }

        static int MajorVersion(string devenv)
        {
            try
            {
                var major = FileVersionInfo.GetVersionInfo(devenv).FileMajorPart;
                if (major > 0) return major;
            }
            catch (FileNotFoundException)
            {
            }

            // ...\Microsoft Visual Studio\2019\Professional\Common7\IDE\devenv.exe
            var folder = Path.GetFileName(Path.GetDirectoryName(EditionFolder(devenv)) ?? "");
            return folder switch
            {
                "2017" => 15,
                "2019" => 16,
                "2022" => 17,
                _ => int.TryParse(folder, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0,
            };
        }

        static string EditionFolder(string devenv) => Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(devenv) ?? "") ?? "") ?? "";

        /// <summary>The marketing year of a Visual Studio major version: 16 → 2019; 0 when unknown.</summary>
        internal static int YearOf(int version) => version switch
        {
            15 => 2017,
            16 => 2019,
            17 => 2022,
            18 => 2026,
            _ => 0,
        };

        internal static string VisualStudioId(int version) =>
            "vs" + (YearOf(version) is var year && year > 0 ? year : version).ToString(CultureInfo.InvariantCulture);

        internal static string VisualStudioName(int version) =>
            version <= 0 ? "Visual Studio"
            : "Visual Studio " + (YearOf(version) is var year && year > 0 ? year : version).ToString(CultureInfo.InvariantCulture);

        /// <summary>"Visual Studio 2019 Professional", from devenv.exe's version and its installation folder.</summary>
        internal static string VisualStudioName(string devenv, int version)
        {
            var edition = Path.GetFileName(EditionFolder(devenv));
            var known = new[] { "Enterprise", "Professional", "Community", "Insiders", "Preview" };
            return known.Contains(edition, StringComparer.OrdinalIgnoreCase) ? VisualStudioName(version) + " " + edition : VisualStudioName(version);
        }

        static string? FindVsCode()
        {
            var candidates = new List<string>();
            // On PATH as ...\Microsoft VS Code\bin\code.cmd; the program is a folder up.
            if (Toolchain.FindOnPath("code.cmd") is { } command && Path.GetDirectoryName(Path.GetDirectoryName(command)) is { } installation)
            {
                candidates.Add(Path.Combine(installation, "Code.exe"));
            }

            var localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
            candidates.Add(Path.Combine(localPrograms, "Microsoft VS Code", "Code.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "Code.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft VS Code", "Code.exe"));
            return candidates.FirstOrDefault(File.Exists);
        }

        static string? FindNotepadPlusPlus()
        {
            var candidates = new List<string>();
            if (Toolchain.FindOnPath("notepad++.exe") is { } onPath) candidates.Add(onPath);
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Notepad++", "notepad++.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Notepad++", "notepad++.exe"));
            return candidates.FirstOrDefault(File.Exists);
        }

        // ---- starting programs ----------------------------------------------------------

        /// <summary>Starts <paramref name="program"/> and returns its process id; a batch file (code.cmd) runs without a console window.</summary>
        static int Start(string program, string arguments, string file)
        {
            var path = FindProgram(program);
            var info = path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", "/d /s /c \"" + Quote(path) + " " + arguments + "\"") { CreateNoWindow = true }
                : new ProcessStartInfo(path, arguments);
            info.UseShellExecute = false;
            info.WorkingDirectory = Path.GetDirectoryName(file) ?? "";

            // Windows gives the foreground only to the program the user works in: let the editor take it.
            NativeMethods.AllowAnyForeground();
            try
            {
                using var process = Process.Start(info);
                return process?.Id ?? 0;
            }
            catch (Win32Exception ex)
            {
                throw new EditorException($"Could not start {program}: {ex.Message}. /editor chooses another editor.");
            }
        }

        /// <summary>A bare program name ("code", "subl") found on PATH, trying .exe, .cmd and .bat.</summary>
        static string FindProgram(string program)
        {
            if (Path.IsPathRooted(program) || program.IndexOfAny(new[] { '\\', '/' }) >= 0) return program;
            var names = Path.HasExtension(program) ? new[] { program } : new[] { program + ".exe", program + ".cmd", program + ".bat" };
            foreach (var name in names)
            {
                if (Toolchain.FindOnPath(name) is { } found) return found;
            }

            return program;
        }

        /// <summary>
        /// The file type's own app. Types Windows would run rather than show (.bat, .ps1, .exe...) open in Notepad instead:
        /// a click on a changed file must never run it.
        /// </summary>
        static void OpenWithWindows(string file)
        {
            NativeMethods.AllowAnyForeground();
            if (!IsRunnable(file))
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }))
                    {
                        return;
                    }
                }
                catch (Win32Exception)
                {
                    // No app is set for the type.
                }
            }

            using (Process.Start(new ProcessStartInfo("notepad.exe", Quote(file)) { UseShellExecute = false }))
            {
            }
        }

        /// <summary>A file Windows would run when opened: PATHEXT and the other types that start something.</summary>
        internal static bool IsRunnable(string file)
        {
            var extension = Path.GetExtension(file);
            if (extension.Length == 0) return false;
            var pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? "";
            var runnable = pathExt.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Concat(new[]
            {
                ".com", ".exe", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msc", ".ps1", ".psm1", ".lnk", ".url",
                ".hta", ".msi", ".msp", ".reg", ".scr", ".pif", ".cpl", ".jar", ".application", ".appref-ms", ".settingcontent-ms",
                ".library-ms", ".search-ms", ".diagcab", ".chm", ".inf", ".ins", ".isp", ".gadget",
            });
            return runnable.Contains(extension, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>A path in quotes; one that ends in '\' (a drive) gets a '.' so the quote is not read as escaped.</summary>
        internal static string Quote(string path) => "\"" + (path.EndsWith("\\", StringComparison.Ordinal) ? path + "." : path) + "\"";
    }
}
