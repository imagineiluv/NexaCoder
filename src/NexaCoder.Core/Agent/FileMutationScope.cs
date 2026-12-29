using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// The files a request limits its changes to: "OrderService.cs만 고쳐 주세요", "change only A.cs and B.cs". Nothing else is changed
    /// then, whatever the model tries. A name that is not found, or found twice, keeps the limit to files of that name: it never
    /// lets more files be changed, and never stops the request either.
    /// </summary>
    internal sealed class FileMutationScope
    {
        const string File = @"(?:`(?<file>[^`\r\n]+?\.[A-Za-z0-9]{1,10})`|""(?<file>[^""\r\n]+?\.[A-Za-z0-9]{1,10})""|(?<file>(?:[A-Za-z]:[\\/])?[\p{L}\p{N}_./\\-]+\.[A-Za-z0-9]{1,10})(?![A-Za-z0-9_]|\.[A-Za-z0-9_]))";
        const string Files = File + @"(?:\s*(?:,\s*(?:and\s+)?|&|\band\b|및|하고|이랑|랑|와|과)\s*" + File + ")*";
        const string Change = @"(?:change|modify|edit|update|fix|repair)";
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        /// <summary>Not what was done already ("A.cs만 수정했는데 빌드가 안 돼요") and not what is not wanted ("A.cs만 고치지 말고").</summary>
        static readonly Regex Korean = new(
            Files + @"\s*(?:파일\s*)?(?:들\s*)?(?:에서\s*)?만\s*(?:좀\s*)?(?:바꾸|바꿔|고치|고쳐|수정|변경|편집)(?!\s*(?:했|한|된|됐|되었|하였|했던))(?!\s*(?:하|바꾸|고치)?지\s*(?:마|말|않))",
            RegexOptions.CultureInvariant);

        static readonly Regex[] English =
        {
            new(@"(?<!not\s)(?<!n't\s)(?<!never\s)\b(?:" + Change + @"\s+(?:the\s+)?only\s+|only\s+" + Change + @"\s+(?:the\s+)?)" + Files, Options),
            new(@"(?<!not\s)(?<!n't\s)(?<!never\s)\b" + Change + @"\s+(?:the\s+)?" + Files + @"\s+only\b", Options),
            // "Fix the rounding bug in Total.cs only": words, then one place.
            new(@"(?<!not\s)(?<!n't\s)(?<!never\s)\b" + Change + @"\s+(?:(?!(?:not|only|and|or|but|in)\b)[\p{L}\p{N}_-]+\s+){1,12}in\s+" + Files + @"\s+only\b", Options),
            new(@"\bonly\s+" + Files + @"\s+(?:should|may|must|can)\s+be\s+(?:changed|modified|edited|updated|fixed)\b", Options),
        };

        /// <summary>"Fix the bug. Only Total.cs."</summary>
        static readonly Regex Alone = new(@"(?:^|[.!?;\n])\s*only\s+" + Files + @"\s*(?:[.!?;\n]|$)", Options);
        static readonly Regex Changing = new(@"\b" + Change + @"\b", Options);

        const int MaxFiles = 10_000;
        const int MaxShown = 5;

        readonly HashSet<string> _paths = new(PathUtil.Comparer);
        readonly HashSet<string> _names = new(PathUtil.Comparer);
        readonly List<string> _refused = new();
        Dictionary<string, (DateTime, long)>? _others;

        FileMutationScope()
        {
        }

        /// <summary>What the model wanted to change and was refused, as it named it.</summary>
        public IReadOnlyList<string> Refused => _refused;

        /// <summary>The files the request names; null when it does not limit its changes to some.</summary>
        public static FileMutationScope? From(string input, ToolContext context)
        {
            var named = Korean.Matches(input).Cast<Match>().Concat(English.SelectMany(e => e.Matches(input).Cast<Match>()));
            if (Changing.IsMatch(input)) named = named.Concat(Alone.Matches(input).Cast<Match>());
            var files = named.SelectMany(m => m.Groups["file"].Captures.Cast<Capture>()).Select(c => PathUtil.ToSlash(c.Value)).Distinct(PathUtil.Comparer).ToList();
            if (files.Count == 0) return null;

            var scope = new FileMutationScope();
            List<string>? all = null;
            foreach (var file in files)
            {
                try
                {
                    var full = context.ResolvePath(file);
                    if (System.IO.File.Exists(full))
                    {
                        scope._paths.Add(full);
                        continue;
                    }

                    // "Services/OrderService.cs", or only the name: wherever it is in the opened folder.
                    all ??= context.Walker.EnumerateFiles(context.Root).Take(MaxFiles).ToList();
                    var end = "/" + file.TrimStart('.', '/');
                    var found = all.Where(f => ("/" + context.Display(f)).EndsWith(end, PathUtil.Comparison)).ToList();
                    scope._paths.UnionWith(found);
                    if (found.Count == 0) scope._names.Add(Path.GetFileName(file));
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
                {
                    scope._names.Add(file.Substring(file.LastIndexOf('/') + 1));
                }
            }

            return scope;
        }

        public bool Allows(string path) => _paths.Contains(path) || _names.Contains(Path.GetFileName(path));

        public bool HasChanges(ToolContext context) => context.Backups.Changes.Any(c => c.Turn == context.Backups.CurrentTurn && Allows(c.Target));

        string FileList(ToolContext context) => string.Join(", ", _paths.Select(context.Display).Concat(_names).Take(MaxShown));

        /// <summary>For the model, with the request.</summary>
        public string Describe(ToolContext context)
        {
            var text = $"The request limits its changes to: {FileList(context)}. Other files can be read, not changed.";
            foreach (var twice in _paths.GroupBy(Path.GetFileName, PathUtil.Comparer).Where(g => g.Count() > 1))
                text += $" There are {twice.Count()} files named {twice.Key}: change the one the request is about.";
            if (_names.Count > 0) text += $" Not found so far: {string.Join(", ", _names)}.";
            return text;
        }

        /// <summary>For the user, when nothing was changed because of the limit.</summary>
        public string DescribeRefused(ToolContext context) =>
            $"Nothing was changed: the request allows changes to {FileList(context)} only, and the model wanted to change {string.Join(", ", _refused.Distinct().Take(MaxShown))}.";

        /// <summary>Why a tool may not run now, or null. What only reads may, and the build and the tests; what changes files, only on these.</summary>
        public string? Refusal(ToolContext context, ITool tool, ToolArgs args)
        {
            if (tool.IsReadOnly || tool.Name is "test" or "build") return null;
            var path = EditVote.EditTools.Contains(tool.Name) ? args.GetString("path") : null;
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && Allows(context.ResolvePath(path))) return null;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                // Refused below, as any other file.
            }

            _refused.Add(string.IsNullOrWhiteSpace(path) ? $"files with {tool.Name}" : path!);
            return Describe(context) + (path is null ? $" {tool.Name} could change others." : "") +
                   " If the task cannot be done like that, say what else has to change and why.";
        }

        /// <summary>The same for a write that a tool is about to do.</summary>
        public string? Refusal(ToolContext context, string fullPath)
        {
            if (Allows(fullPath)) return null;
            _refused.Add(context.Display(fullPath));
            return Describe(context);
        }

        /// <summary>Before the build or the tests run: they are the project's own code and may write files.</summary>
        public void BeforeCheck(ToolContext context) => _others = Others(context);

        /// <summary>The other files a build or a test run changed, for the user; null when there are none.</summary>
        public string? AfterCheck(ToolContext context)
        {
            if (_others is not { } before || Others(context) is not { } after) return null;
            var changed = after.Where(f => !before.TryGetValue(f.Key, out var was) || was != f.Value).Select(f => f.Key)
                .Concat(before.Keys.Where(f => !after.ContainsKey(f))).Select(context.Display).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            _others = null;
            return changed.Count == 0 ? null
                : $"The build or the tests changed {string.Join(", ", changed.Take(MaxShown))}{(changed.Count > MaxShown ? $" and {changed.Count - MaxShown} more" : "")}; the request limits changes to {FileList(context)}.";
        }

        Dictionary<string, (DateTime, long)>? Others(ToolContext context)
        {
            try
            {
                var files = context.Walker.EnumerateFiles(context.Root).Take(MaxFiles + 1).ToList();
                return files.Count > MaxFiles ? null
                    : files.Where(f => !Allows(f)).Select(f => new FileInfo(f)).Where(f => f.Exists).ToDictionary(f => f.FullName, f => (f.LastWriteTimeUtc, f.Length), PathUtil.Comparer);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
