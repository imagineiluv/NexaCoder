using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// """ where "\"" was meant. In the JSON of a call a quote in a C# string needs two levels of \, and an 8B model leaves one out: it sent the same new file
    /// nine times, and each time the C# compiler read """ as the start of a raw string. What was meant can be told from what stands around the quotes.
    /// </summary>
    static class QuoteRuns
    {
        // Not the end of "\"" and "a\"\"", and not a verbatim string, where "" is right.
        static readonly Regex Run = new(@"(?<![""\\@])(?<dollar>\$?)(?<quotes>""{3,})", RegexOptions.CultureInvariant);

        /// <summary>The text with such quotes written as C# needs them, and what was done; null when there are none, when they are right, or when it does not help.</summary>
        /// <param name="before">The file as it was: its lines stay as they are. Null for a new file.</param>
        /// <param name="version">The C# version of the project; raw strings come with C# 11.</param>
        public static (string Text, string What)? Repair(string text, string? before, LanguageVersion? version = null)
        {
            if (text.IndexOf("\"\"\"", StringComparison.Ordinal) < 0) return null;
            var options = CSharpStructure.ParseOptions.WithLanguageVersion(version ?? CSharpStructure.ParseOptions.LanguageVersion);
            var errors = Lines(text, options);
            if (errors.Count == 0) return null;

            var known = new HashSet<string>(before is null ? Array.Empty<string>() : TextFile.SplitLines(before).ToArray(), StringComparer.Ordinal);
            var lines = text.Split('\n');
            var changed = new List<int>();
            string? from = null, to = null;
            for (int i = 0; i < lines.Length; i++)
            {
                if (known.Contains(lines[i].TrimEnd('\r')) || Line(lines[i]) is not { } done) continue;
                changed.Add(i + 1);
                (from, to) = (from ?? done.From, to ?? done.To);
                lines[i] = done.Text;
            }

            if (changed.Count == 0) return null;
            var repaired = string.Join("\n", lines);
            var left = Lines(repaired, options);
            if (left.Count >= errors.Count || left.Any(changed.Contains)) return null;
            return (repaired, $"{from} at line {string.Join(", ", changed.Take(5))}{(changed.Count > 5 ? ", ..." : "")} was written as {to}: a quote in a C# string is \\\"");
        }

        /// <summary>The same for a piece of code that stands in a file already, such as an old_string; null when it has no such quotes.</summary>
        public static string? Meant(string piece)
        {
            if (piece.IndexOf("\"\"\"", StringComparison.Ordinal) < 0) return null;
            var lines = piece.Split('\n').Select(l => Line(l)?.Text ?? l);
            var meant = string.Join("\n", lines);
            return meant == piece ? null : meant;
        }

        /// <summary>The lines with errors. A raw string in a project before C# 11 is one too, which the compiler says only later.</summary>
        static List<int> Lines(string text, CSharpParseOptions options)
        {
            var tree = CSharpSyntaxTree.ParseText(text, options);
            var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Location);
            if (options.LanguageVersion < LanguageVersion.CSharp11) errors = errors.Concat(tree.GetRoot().DescendantTokens().Where(IsRaw).Select(t => t.GetLocation()));
            return errors.Select(l => l.GetLineSpan().StartLinePosition.Line + 1).ToList();
        }

        static bool IsRaw(SyntaxToken token) => token.Kind() is SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or
            SyntaxKind.InterpolatedSingleLineRawStringStartToken or SyntaxKind.InterpolatedMultiLineRawStringStartToken;

        static (string Text, string From, string To)? Line(string line)
        {
            if (line.Contains("@\"") || line.Contains("@$\"") || line.TrimStart().StartsWith("//", StringComparison.Ordinal)) return null;
            var runs = Run.Matches(line).Cast<Match>().ToList();
            if (runs.Count == 0) return null;
            var sb = new StringBuilder();
            string? from = null, to = null;
            int at = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                var run = runs[i];
                string found, meant;
                int end = run.Index + run.Length;
                if (run.Groups["dollar"].Length == 0 && IsCode(line, end))
                {
                    // Contains("""), Replace(""", """"), """ + text + """: each is a string of quotes and nothing else.
                    found = run.Value;
                    meant = "\"" + string.Concat(Enumerable.Repeat("\\\"", run.Length - 2)) + "\"";
                }
                else
                {
                    // $"""{value}""": a text with a quote on each side.
                    if (i + 1 >= runs.Count || runs[i + 1].Groups["dollar"].Length > 0) return null;
                    var close = runs[++i];
                    end = close.Index + close.Length;
                    found = line.Substring(run.Index, end - run.Index);
                    meant = run.Groups["dollar"].Value + "\"\\\"" + line.Substring(run.Index + run.Length, close.Index - run.Index - run.Length) + "\\\"\"";
                }

                sb.Append(line, at, run.Index - at).Append(meant);
                at = end;
                (from, to) = (from ?? found, to ?? meant);
            }

            return (sb.Append(line, at, line.Length - at).ToString(), from!, to!);
        }

        /// <summary>What follows is code, so the string is at its end: ") ", ", x", " + y", ";".</summary>
        static bool IsCode(string line, int at) => at >= line.Length || char.IsWhiteSpace(line[at]) || ").,;+:]}?".IndexOf(line[at]) >= 0;
    }
}
