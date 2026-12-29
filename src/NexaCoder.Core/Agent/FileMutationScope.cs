using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>A narrowly recognized explicit single-file mutation boundary. Unknown paths never broaden authority.</summary>
    internal sealed class FileMutationScope
    {
        const string BareFile = @"[\p{L}\p{N}_./\\-]+\.[A-Za-z0-9]{1,10}(?![A-Za-z0-9_]|\.[A-Za-z0-9_])";
        const string File = @"(?:`(?<file>[^`\r\n]+?\.[A-Za-z0-9]{1,10})`|""(?<file>[^""\r\n]+?\.[A-Za-z0-9]{1,10})""|(?<file>" + BareFile + "))";
        static readonly Regex Korean = new(File + @"\s*(?:파일\s*)?만\s*(?:바꾸|수정|변경|고치|고쳐|편집)", RegexOptions.CultureInvariant);
        static readonly Regex English = new(@"\b(?:(?:change|modify|edit|update|fix)\s+(?:the\s+)?only\s+|only\s+(?:change|modify|edit|update|fix)\s+(?:the\s+)?)" + File, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex EnglishSuffix = new(@"\b(?:change|modify|edit|update|fix)\s+(?:the\s+)?" + File + @"\s+only\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // Bounded verb clause ending in one explicitly named location, not a general natural-language inference.
        static readonly Regex EnglishLocationSuffix = new(@"\b(?:change|modify|edit|update|fix|repair)\s+(?:(?!(?:not|only|and|or|but|in)\b)[\p{L}\p{N}_-]+\s+){1,12}in\s+" + File + @"\s+only\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex EnglishPassive = new(@"\bonly\s+" + File + @"\s+(?:should|may|must|can)\s+be\s+(?:changed|modified|edited|updated|fixed)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex EnglishStandalone = new(@"(?:^|[.!?;\n])\s*only\s+" + File + @"\s*(?:[.!?;\n]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex EnglishNegated = new(@"(?:do\s+not|don'?t|never|not)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ExtraFile = new(@"^\s*(?:and\b|,|&|및\b|와|과)\s*" + File, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex PriorFile = new(File + @"\s*(?:and\b|,|&|및\b|와|과)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Negated = new(@"(?:하지\s*(?:마|말|않)|지\s*(?:마|말|않))", RegexOptions.CultureInvariant);
        static readonly HashSet<string> Reads = new(StringComparer.Ordinal) { "read", "glob", "grep", "outline", "find_symbol", "find_references", "compare_projects", "changes", "todo_write" };
        readonly string? _path;
        Dictionary<string, string>? _outsideBefore;
        bool _violated;
        public bool RefusedMutation { get; private set; }
        public void MarkRefused() => RefusedMutation = true;
        public bool HasAllowedChanges(ToolContext context) => context.Backups.Changes.Any(c => c.Turn == context.Backups.CurrentTurn && Allows(context, c.Target));
        public bool AuditIncomplete { get; private set; }
        public string? Problem { get; }
        internal string? Target => _path;
        FileMutationScope(string? path, string? problem) { _path = path; Problem = problem; }

        public static FileMutationScope? From(string input, ToolContext context)
        {
            var matches = Korean.Matches(input).Cast<Match>().Concat(English.Matches(input).Cast<Match>()).Concat(EnglishSuffix.Matches(input).Cast<Match>()).Concat(EnglishLocationSuffix.Matches(input).Cast<Match>()).Concat(EnglishPassive.Matches(input).Cast<Match>()).ToList();
            if (Regex.IsMatch(input, @"\b(?:change|modify|edit|update|fix|repair)\b", RegexOptions.IgnoreCase))
                matches.AddRange(EnglishStandalone.Matches(input).Cast<Match>());
            if (matches.Count == 0) return null;
            var names = matches.Select(m => m.Groups["file"].Value.Replace('\\', '/')).Distinct(PathUtil.Comparer).ToList();
            if (names.Count != 1 || matches.Any(m =>
                ExtraFile.IsMatch(input.Substring(m.Index + m.Length)) ||
                PriorFile.IsMatch(input.Substring(0, m.Index)) || EnglishNegated.IsMatch(input.Substring(0, m.Index)) ||
                Negated.IsMatch(input.Substring(m.Index + m.Length, Math.Min(10, input.Length - m.Index - m.Length)))))
                return new FileMutationScope(null, "The file-only constraint is ambiguous. Specify one exact repository-relative file.");
            string name = names[0];
            try
            {
                if (Path.IsPathRooted(name) || name.Split('/').Any(p => p == ".."))
                    return new FileMutationScope(null, "The file-only constraint requires a repository-relative path.");
                string[] candidates;
                if (name.Contains("/"))
                    candidates = new[] { context.ResolvePath(name) };
                else
                {
                    var files = context.Walker.EnumerateFiles(context.Root).Take(10001).ToArray();
                    if (files.Length > 10000 || context.Walker.UnreadableUnder(context.Root).Count > 0)
                        return new FileMutationScope(null, "The file-only basename cannot be resolved unambiguously. Specify its repository-relative path.");
                    candidates = files.Where(f => PathUtil.Comparer.Equals(Path.GetFileName(f), name)).ToArray();
                }
                if (candidates.Length != 1 || !PathUtil.IsUnder(context.Root, candidates[0]) || !System.IO.File.Exists(candidates[0]))
                    return new FileMutationScope(null, "The file-only constraint is ambiguous or the file is unavailable. Specify one existing repository-relative file.");
                var scope = new FileMutationScope(candidates[0], null);
                scope._outsideBefore = scope.CaptureOutside(context);
                scope.AuditIncomplete = scope._outsideBefore is null;
                return scope;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            { return new FileMutationScope(null, "The file-only path cannot be safely resolved."); }
        }

        public bool Allows(ToolContext context, string path) => _path is not null && PathUtil.IsUnder(context.Root, path) && PathUtil.Comparer.Equals(_path, path) && System.IO.File.Exists(path);
        public string Describe(ToolContext context) => Problem ?? "Explicit file-only mutation boundary: " + context.Display(_path!) + ". Other source/test files are read-only.";
        public string? Refusal(ToolContext context, string tool, ToolArgs args)
        {
            if (Reads.Contains(tool)) return null;
            if (tool == "test" || tool == "build")
            {
                // Custom commands may execute arbitrary mutators; the explicit file boundary is narrower.
                if (!string.IsNullOrWhiteSpace(context.Config.Build.BuildCommand) || !string.IsNullOrWhiteSpace(context.Config.Build.TestCommand))
                    return "The file-only boundary does not permit arbitrary configured build/test commands. Use the normal build/test runner.";
                return null;
            }
            if (!EditVote.EditTools.Contains(tool)) return "The file-only boundary blocks arbitrary or multi-file mutation tools. Use edit/write/replace_symbol on the authorized file only.";
            try
            {
                var path = args.GetString("path");
                if (!string.IsNullOrWhiteSpace(path) && Allows(context, context.ResolvePath(path))) return null;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { }
            return Describe(context) + " This edit is outside the file-only boundary.";
        }

        // Best-effort independent observation of visible readable source, not a hostile-process sandbox.
        // Never read files whose read permission is not already granted; ignore generated/VCS paths.
        Dictionary<string, string>? CaptureOutside(ToolContext context)
        {
            var result = new Dictionary<string, string>(PathUtil.Comparer);
            long bytes = 0;
            int scanned = 0;
            try
            {
                foreach (var f in context.Walker.EnumerateFiles(context.Root).Take(10001))
                {
                    if (++scanned > 10000) return null;
                    if (PathUtil.Comparer.Equals(f, _path) || !context.Permissions.CanProceedWithoutPrompt("read", context.Display(f))) continue;
                    if (result.Count == 10000 || (bytes += new FileInfo(f).Length) > 64L * 1024 * 1024) return null;
                    var hash = BackupStore.Hash(f);
                    if (hash is null || hash == BackupStore.Unreadable) return null;
                    result[f] = hash;
                }
                return result;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { return null; }
        }

        public bool HasOutsideChanges(ToolContext context)
        {
            if (_violated || context.Backups.Changes.Any(c => c.Turn == context.Backups.CurrentTurn && !Allows(context, c.Target))) return _violated = true;
            if (_outsideBefore is null || CaptureOutside(context) is not { } after) { AuditIncomplete = true; return false; }
            return _violated = _outsideBefore.Count != after.Count || _outsideBefore.Any(p => !after.TryGetValue(p.Key, out var hash) || hash != p.Value);
        }
    }
}
