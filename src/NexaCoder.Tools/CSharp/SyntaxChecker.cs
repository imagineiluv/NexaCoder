using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NexaCoder.Tools.CSharp
{
    public sealed record SyntaxProblem(int Line, int Column, string Id, string Message);

    /// <summary>Parse-level C# check run after every edit. Only errors the edit introduced are reported.</summary>
    public static class SyntaxChecker
    {
        public static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

        /// <summary>The files whose syntax is checked: C#, the XML that the build and WPF read, and JSON.</summary>
        /// <param name="text">What the file holds before the change; null for a new one.</param>
        public static bool Checks(string path, string? text) => IsCSharp(path) || XmlChecker.IsXml(path) || (text is null ? JsonChecker.IsJson(path) : JsonChecker.IsValid(text));

        public static IReadOnlyList<SyntaxProblem> Errors(string path, string text) =>
            IsCSharp(path) ? Errors(text) : XmlChecker.IsXml(path) ? XmlChecker.Errors(text) : JsonChecker.IsJson(path) ? JsonChecker.Errors(text) : Array.Empty<SyntaxProblem>();

        /// <summary>Errors that a change of the file at <paramref name="path"/> brings. In XML and JSON only the first error is known, so a broken file cannot get a new one.</summary>
        public static IReadOnlyList<SyntaxProblem> NewErrors(string path, string before, string after) =>
            IsCSharp(path) ? NewErrors(before, after)
            : XmlChecker.IsXml(path) ? (XmlChecker.Errors(before).Count == 0 ? XmlChecker.Errors(after) : Array.Empty<SyntaxProblem>())
            : JsonChecker.IsValid(before) ? JsonChecker.Errors(after) : Array.Empty<SyntaxProblem>();

        /// <summary>What the file has to be: "C#", "XML" or "JSON".</summary>
        public static string Language(string path) => IsCSharp(path) ? "C#" : XmlChecker.IsXml(path) ? "XML" : "JSON";

        public static IReadOnlyList<SyntaxProblem> Errors(string text) =>
            CSharpStructure.Parse(text).GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d =>
                {
                    var p = d.Location.GetLineSpan().StartLinePosition;
                    return new SyntaxProblem(p.Line + 1, p.Character + 1, d.Id, d.GetMessage());
                })
                .ToList();

        /// <summary>Errors in <paramref name="after"/> that were not already in <paramref name="before"/> (matched by id and message).</summary>
        public static IReadOnlyList<SyntaxProblem> NewErrors(string before, string after)
        {
            var existing = new Dictionary<(string, string), int>();
            foreach (var e in Errors(before))
            {
                var key = (e.Id, e.Message);
                existing[key] = existing.GetValueOrDefault(key) + 1;
            }

            var result = new List<SyntaxProblem>();
            foreach (var e in Errors(after))
            {
                var key = (e.Id, e.Message);
                if (existing.TryGetValue(key, out var n) && n > 0) existing[key] = n - 1;
                else result.Add(e);
            }

            return result;
        }

        public static string Format(IReadOnlyList<SyntaxProblem> problems, int max = 10)
        {
            var sb = new StringBuilder();
            foreach (var p in problems.Take(max)) sb.Append($"  line {p.Line}, col {p.Column}: {p.Id} {p.Message}\n");
            if (problems.Count > max) sb.Append($"  ... and {problems.Count - max} more\n");
            return sb.ToString().TrimEnd();
        }
    }
}
