using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// "금액이 40,000원 이상인 주문은 줄 배경을 LightYellow로 표시", and no file has LightYellow. An 8B model wrote the event handler three times in its text and never with a tool, its summary
    /// said "Added CellFormatting event handler", and its answer that all requirements are met. A name written like one in code can be looked up.
    /// </summary>
    public static class AskedNames
    {
        const int MaxShown = 5, MaxFiles = 20000, MaxBytes = 1_000_000;
        static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(3);

        // Two words in one: LightYellow, OrderCsv, SearchText. One word alone ("Total") is in every text.
        static readonly Regex Name = new(@"(?<![A-Za-z0-9_])[A-Z][a-z0-9]+(?:[A-Z][a-z0-9]*)+(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);

        // "AggregateException으로 감싸지 않습니다", "StringBuilder 없이", "without LinqKit"
        static readonly Regex NotAfter = new(@"^[^.\n]{0,20}?(?:않|말고|마세요|말아|없이|대신|빼고|제외|아니라|아닌)", RegexOptions.CultureInvariant);
        static readonly Regex NotBefore = new(@"\b(?:not?|without|instead of|rather than|never|don't|avoid)\b[^.\n]{0,20}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // A pasted message, a line of a stack trace or of a build: they tell what goes wrong.
        static readonly Regex Report = new(@"Exception\s*:|\b(?:error|warning)\s+[A-Z]{2,}\d+|^\s*(?:at|위치:)\s+\S+\(", RegexOptions.CultureInvariant);

        // What a request talks about without wanting it in the code.
        static readonly HashSet<string> Products = new(StringComparer.OrdinalIgnoreCase)
        {
            "WinForms", "WinForm", "WebForms", "GitHub", "GitLab", "PowerShell", "JavaScript", "TypeScript", "NuGet", "VisualStudio", "ReSharper", "DevExpress", "MsBuild", "PostgreSql", "MySql", "SqLite", "NexaCoder", "YouTube", "OneDrive",
        };

        static readonly HashSet<string> Code = new(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".xaml", ".csproj", ".vb", ".resx", ".config", ".settings", ".props", ".targets", ".json", ".xml", ".razor", ".cshtml", ".aspx", ".ascx", ".html", ".css", ".js", ".ts", ".sql", ".cpp", ".h", ".py", ".ps1", ".yaml", ".yml",
        };

        /// <summary>The names a request asks for, in its order. Not the exceptions: "InvalidOperationException이 납니다" tells what goes wrong.</summary>
        internal static IReadOnlyList<string> In(string request) => request.Split('\n').Where(l => !Report.IsMatch(l)).SelectMany(line => Name.Matches(line).Cast<Match>()
            .Where(m => !m.Value.EndsWith("Exception", StringComparison.Ordinal) && !Products.Contains(m.Value))
            .Where(m => !NotAfter.IsMatch(line.Substring(m.Index + m.Length)) && !NotBefore.IsMatch(line.Substring(0, m.Index)))
            .Select(m => m.Value)).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>What to say when a request names something that no file had before its changes and none has after them; else null.</summary>
        public static string? Missing(string request, IReadOnlyList<ChangedFile> files, ToolContext context)
        {
            var left = In(request).ToList();
            if (left.Count == 0 || files.Count == 0) return null;
            var clock = Stopwatch.StartNew();
            try
            {
                // One that was there before was taken out or renamed.
                foreach (var file in files.SelectMany(f => new[] { f.Exists ? f.Target : null, f.Original }).Where(f => f is not null && File.Exists(f)))
                {
                    if (Look(left, TextFile.Read(file!).Text)) return null;
                }

                foreach (var file in context.Walker.EnumerateFiles(context.Root).Take(MaxFiles))
                {
                    if (Look(left, Path.GetFileName(file))) return null;
                    if (!Code.Contains(Path.GetExtension(file)) || new FileInfo(file).Length > MaxBytes) continue;
                    if (clock.Elapsed > TimeLimit) return null; // not all was seen
                    if (Look(left, TextFile.Read(file).Text)) return null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null; // only a hint
            }

            var names = string.Join(", ", left.Take(MaxShown));
            var part = request.Split('\n').FirstOrDefault(l => Has(l, left[0]))?.Trim() ?? "";
            return $"The request names {names}, and no file has {(left.Count == 1 ? "it" : "them")}: that part is not in the code, whatever was said about it" +
                   (part.Length is > 0 and <= 200 ? $" (\"{part}\")" : "") + ". Code that stands in an answer is in no file. Make that change with edit or replace_symbol.";
        }

        /// <summary>Takes the names out that the text has; true when none is left.</summary>
        static bool Look(List<string> left, string text)
        {
            left.RemoveAll(n => Has(text, n));
            return left.Count == 0;
        }

        static bool Has(string text, string name)
        {
            for (int at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                if ((at == 0 || !IsWord(text[at - 1])) && (at + name.Length == text.Length || !IsWord(text[at + name.Length]))) return true;
            }

            return false;
        }

        static bool IsWord(char c) => c is '_' or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
    }
}
