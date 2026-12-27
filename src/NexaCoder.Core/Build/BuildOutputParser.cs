using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Build
{
    public sealed record BuildDiagnostic(
        string Severity,
        string Code,
        string Message,
        string? File,
        int Line,
        int Column,
        string? Project,
        string? Origin)
    {
        public bool IsError => Severity == "error";

        /// <summary>Errors from the build setup (NuGet, the .NET SDK, MSBuild itself) rather than from source code.</summary>
        public bool IsSetupProblem =>
            Code.StartsWith("NU", StringComparison.OrdinalIgnoreCase)
            || Code.StartsWith("NETSDK", StringComparison.OrdinalIgnoreCase)
            || Code.StartsWith("MSB", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads MSBuild's canonical message format, which csc, vbc, NuGet and MSBuild all use:
    /// <c>origin(line,col): [subcategory] error|warning CODE: text [project]</c>.
    /// The keywords "error" and "warning" are not translated, so this works with localized tools too.
    /// </summary>
    public static class BuildOutputParser
    {
        static readonly Regex Canonical = new(
            @"^\s*(?:(?<origin>.*?)(?:\((?<line>\d+)(?:,(?<col>\d+))?(?:,\d+)*\))?\s*:\s*)?" +
            @"(?:(?<sub>[^:\s][^:]*?)\s+)?(?<sev>error|warning)\s*(?<code>[A-Za-z]+[0-9]+)?\s*:\s*(?<msg>.*?)" +
            @"(?:\s+\[(?<proj>[^\[\]]+)\])?\s*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        static readonly HashSet<string> ToolOrigins = new(StringComparer.OrdinalIgnoreCase)
        {
            "MSBUILD", "CSC", "VBC", "FSC", "EXEC", "LINK", "NUGET", "SGEN", "RESGEN", "AL", "LC",
        };

        public static IReadOnlyList<BuildDiagnostic> Parse(IEnumerable<string> lines, string workingDirectory)
        {
            var result = new List<BuildDiagnostic>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                if (TryParse(line, workingDirectory) is not { } d) continue;
                // Collapse duplicated summary/TFM output only within the same project and source span.
                // A shared source file may be compiled under different references in two projects.
                var key = $"{d.Project}|{d.Severity}|{d.Code}|{d.File ?? d.Origin}|{d.Line}|{d.Column}|{d.Message}";
                if (seen.Add(key)) result.Add(d);
            }

            return result;
        }

        public static BuildDiagnostic? TryParse(string line, string workingDirectory)
        {
            if (line.Length > 4000) return null;
            if (line.IndexOf("error", StringComparison.Ordinal) < 0 && line.IndexOf("warning", StringComparison.Ordinal) < 0) return null;
            var m = Canonical.Match(line);
            if (!m.Success) return null;

            var origin = m.Groups["origin"].Value.Trim();
            var project = m.Groups["proj"].Success ? m.Groups["proj"].Value.Trim() : null;
            if (project is not null)
            {
                // Multi-targeting adds "::TargetFramework=net8.0".
                int colons = project.IndexOf("::", StringComparison.Ordinal);
                if (colons > 0) project = project.Substring(0, colons);
                if (!LooksLikePath(project)) project = null;
            }

            int.TryParse(m.Groups["line"].Value, out var lineNumber);
            int.TryParse(m.Groups["col"].Value, out var column);

            string? file = null;
            if (origin.Length > 0 && !ToolOrigins.Contains(origin) && (lineNumber > 0 || LooksLikePath(origin)))
            {
                file = ResolveFile(origin, project, workingDirectory);
            }

            var message = m.Groups["msg"].Value.Trim();
            var code = m.Groups["code"].Success ? m.Groups["code"].Value : "";
            if (message.Length == 0 && code.Length == 0) return null;
            return new BuildDiagnostic(m.Groups["sev"].Value, code, message, file, lineNumber, column, project,
                file is null && origin.Length > 0 ? origin : null);
        }

        static bool LooksLikePath(string value) =>
            value.IndexOf('\\') >= 0 || value.IndexOf('/') >= 0 || Path.HasExtension(value);

        static string? ResolveFile(string origin, string? project, string workingDirectory)
        {
            try
            {
                if (Path.IsPathRooted(origin)) return Path.GetFullPath(origin);
                var baseDir = project is not null && Path.IsPathRooted(project) ? Path.GetDirectoryName(project) : workingDirectory;
                return Path.GetFullPath(Path.Combine(baseDir ?? workingDirectory, origin));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        public static int CountErrors(IEnumerable<BuildDiagnostic> diagnostics) => diagnostics.Count(d => d.IsError);
    }
}
