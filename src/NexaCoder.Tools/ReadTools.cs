using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools.Excel;

namespace NexaCoder.Tools
{
    public sealed class ReadTool : ITool
    {
        /// <summary>A file up to this long is shown whole the first time (not in the tracker yet): in parts it takes several calls to see it.</summary>
        const int ShortFileLines = 200;

        public string Name => "read";

        public string Description =>
            "Read a text file with line numbers, or list a directory. For large files use offset/limit, " +
            "or symbol to read one C# type or member (e.g. \"OrderService.Submit\"). An Excel workbook (.xlsx) is shown as a table.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("File or directory path, relative to the repository root."), true),
            ("offset", Schema.Integer("First line to read (1-based)."), false),
            ("limit", Schema.Integer("Maximum number of lines to read."), false),
            ("symbol", Schema.String("C# type or member to read instead of a line range."), false),
            ("sheet", Schema.String("Excel only: sheet or range, e.g. \"Orders\" or \"Orders!C5:H40\". Default: the first sheet."), false));

        public string Summarize(ToolArgs args)
        {
            var path = args.GetString("path");
            if ((args.GetString("symbol") is { Length: > 0 } s ? s : args.GetString("sheet")) is { Length: > 0 } symbol) return $"read {path} [{symbol}]";
            var offset = args.GetInt("offset");
            var limit = args.GetInt("limit");
            return offset is null && limit is null ? $"read {path}" : $"read {path}:{offset ?? 1}+{limit?.ToString() ?? "..."}";
        }

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var full = context.ResolvePath(args.RequireString("path"));
            var display = context.Display(full);

            if (Directory.Exists(full))
            {
                var deniedDir = await context.AuthorizeAsync("read", full, $"List {display}", null, cancellationToken);
                return deniedDir is not null ? ToolResult.Error(deniedDir) : ToolResult.Ok(ListDirectory(full, context));
            }

            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist.{ToolHelpers.SuggestSimilar(full, context)}");

            var denied = await context.AuthorizeAsync("read", full, $"Read {display}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (Workbook.IsWorkbook(full))
            {
                var where = args.GetString("sheet") is { Length: > 0 } sheet ? sheet : args.GetString("symbol");
                return WorkbookText.Read(full, display, where, args.GetInt("offset"), args.GetInt("limit"), context.Limits, cancellationToken);
            }

            if (ImageFile.IsImage(full)) return ToolResult.Error($"{display} is a picture, and this tool reads text. The user can attach it to a request with @{display}.");

            var info = new FileInfo(full);
            if (info.Length > context.Limits.MaxFileBytes)
            {
                return ToolResult.Error($"{display} is too large ({info.Length:N0} bytes). Use grep to find the lines you need, then read with offset/limit.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var bytes = File.ReadAllBytes(full);
            if (TextFile.LooksBinary(bytes)) return ToolResult.Error($"{display} is a binary file.");
            var text = TextFile.Decode(bytes).Text;
            bool first = !context.Tracker.HasRead(full);
            context.Tracker.Record(full);

            var lines = TextFile.SplitLines(text);
            if (lines.Count == 0) return ToolResult.Ok($"{display} is empty.");

            int maxLines = Math.Max(1, context.Limits.ReadMaxLines);
            int start;
            int count;
            string note = "";
            var symbol = args.GetString("symbol");
            if (symbol is not null && symbol.Trim().Length > 0)
            {
                if (!SyntaxChecker.IsCSharp(full)) return ToolResult.Error("symbol only works for C# files; use offset and limit.");
                var symbols = CSharpStructure.Collect(CSharpStructure.Parse(text));
                var matches = CSharpStructure.FindSymbols(symbols, symbol);
                if (matches.Count == 0)
                {
                    return ToolResult.Error($"No declaration named '{symbol}' in {display}. Declared: {CSharpStructure.Brief(symbols)}");
                }

                var target = matches[0];
                start = CSharpStructure.ExtendedStartLine(target.Node);
                count = target.EndLine - start + 1;
                maxLines *= 2;
                if (matches.Count > 1) note = $" [{matches.Count} matches; others start at line {string.Join(", ", matches.Skip(1).Select(m => m.StartLine))}]";
            }
            else
            {
                start = Math.Max(1, args.GetInt("offset") ?? 1);
                count = args.GetInt("limit") is int l && l > 0 ? l : maxLines;
                if (first && (start > 1 || count < lines.Count) && lines.Count <= Math.Min(ShortFileLines, maxLines) &&
                    lines.Sum(x => Math.Min(x.Length, context.Limits.LineMaxChars) + 30) <= context.Limits.ReadMaxBytes)
                {
                    start = 1;
                    count = lines.Count;
                    note = " [a short file: this is all of it]";
                }
            }

            count = Math.Min(count, maxLines);
            if (start > lines.Count) return ToolResult.Error($"offset {start} is past the end of {display} ({lines.Count} lines).");

            var body = new StringBuilder();
            int end = start - 1;
            int chars = 0;
            for (int i = start; i <= lines.Count && i < start + count; i++)
            {
                var line = lines[i - 1];
                if (line.Length > context.Limits.LineMaxChars) line = line.Substring(0, context.Limits.LineMaxChars) + " ...(line truncated)";
                var formatted = $"{i,5}| {line}\n";
                if (chars + formatted.Length > context.Limits.ReadMaxBytes && i > start) break;
                body.Append(formatted);
                chars += formatted.Length;
                end = i;
            }

            var sb = new StringBuilder($"{display} (lines {start}-{end} of {lines.Count}){note}\n");
            sb.Append(body);
            if (end < lines.Count && string.IsNullOrWhiteSpace(symbol))
            {
                sb.Append($"... {lines.Count - end} more lines. Continue with offset={end + 1}");
                sb.Append(SyntaxChecker.IsCSharp(full) && start == 1 ? ", or use outline to see the structure." : ".");
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        static string ListDirectory(string directory, ToolContext context)
        {
            var sb = new StringBuilder($"{context.Display(directory)}/\n");
            int shown = 0;
            string[] dirs;
            string[] files;
            try
            {
                dirs = Directory.GetDirectories(directory);
                files = Directory.GetFiles(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"Cannot list {context.Display(directory)}: {ex.Message}";
            }

            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (var d in dirs)
            {
                var name = Path.GetFileName(d);
                if (name is ".git" or ".nexacoder") continue;
                if (shown++ >= 200) break;
                bool skipped = FileWalker.AlwaysSkippedDirectories.Contains(name) || context.Walker.IsIgnored(d);
                sb.Append("  ").Append(name).Append('/').Append(skipped ? "  (ignored)" : "").Append('\n');
            }

            foreach (var f in files)
            {
                if (shown++ >= 200)
                {
                    sb.Append($"  ... ({dirs.Length + files.Length} entries in total)\n");
                    break;
                }

                long size = new FileInfo(f).Length;
                sb.Append("  ").Append(Path.GetFileName(f)).Append($"  ({ToolHelpers.FormatSize(size)})\n");
            }

            return sb.ToString().TrimEnd();
        }
    }

    public sealed class GlobTool : ITool
    {
        public string Name => "glob";

        public string Description =>
            "Find files by name pattern, newest first; respects .gitignore. A pattern without '/' matches file names " +
            "at any depth (e.g. \"*.csproj\"); use \"src/**/*Service.cs\" to match paths.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("pattern", Schema.String("Glob pattern."), true),
            ("path", Schema.String("Directory to search (default: repository root). For a folder outside the repository, its full path."), false));

        public string Summarize(ToolArgs args) => $"glob {args.GetString("pattern")}" + (args.GetString("path") is { Length: > 0 } p ? $" in {p}" : "");

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var pattern = args.RequireString("pattern").Replace('\\', '/').Trim();
            if (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern.Substring(2);
            pattern = pattern.TrimStart('/');
            var baseDir = context.ResolvePath(args.GetString("path"));
            if (!Directory.Exists(baseDir)) return ToolResult.Error($"{context.Display(baseDir)} is not a directory.");
            var denied = await context.AuthorizeAsync("read", baseDir, $"Search {context.Display(baseDir)}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            bool nameOnly = !pattern.Contains('/');
            var regex = Glob.ToRegex(pattern);
            var found = new List<(string Path, DateTime Time)>();
            foreach (var file in context.Walker.EnumerateFiles(baseDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = nameOnly ? Path.GetFileName(file) : PathUtil.Relative(baseDir, file);
                if (regex.IsMatch(candidate)) found.Add((file, File.GetLastWriteTimeUtc(file)));
            }

            if (found.Count == 0)
            {
                var skipped = context.Walker.EnumerateSkipped(baseDir).Take(ToolHelpers.MaxSkippedFiles)
                    .Where(f => regex.IsMatch(nameOnly ? Path.GetFileName(f) : PathUtil.Relative(baseDir, f))).Take(5).Select(context.Display).ToList();
                return ToolResult.Ok($"No files match '{pattern}'. " + ToolHelpers.Searched(baseDir, null, context) + ToolHelpers.OnlySkipped(skipped));
            }

            int max = Math.Max(1, context.Limits.GlobMaxResults);
            var sb = new StringBuilder();
            var newest = found.OrderByDescending(f => f.Time).Select(f => f.Path).ToList();
            foreach (var path in newest.Take(max)) sb.Append(context.Display(path)).Append('\n');
            if (found.Count > max) sb.Append($"... showing {max} of {found.Count} files; narrow the pattern or path.").Append(ToolHelpers.NotShown(baseDir, newest, max, context));
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }
    }

    public sealed class GrepTool : ITool
    {
        public string Name => "grep";

        public string Description =>
            "Search file contents with a .NET regular expression; respects .gitignore. Returns path:line: text. " +
            "Use include to filter file names (e.g. \"*.cs\"), files_only for a wide search, context to see the lines around each match.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("pattern", Schema.String("Regular expression to search for."), true),
            ("path", Schema.String("File or directory to search (default: repository root). For a folder outside the repository, its full path."), false),
            ("include", Schema.String("Glob for file names or paths to search, e.g. \"*.cs\" or \"src/**/*.ts\"."), false),
            ("ignore_case", Schema.Boolean("Case-insensitive search."), false),
            ("context", Schema.Integer("Lines to show before and after each match, 0 to 3."), false),
            ("files_only", Schema.Boolean("Only the names of the files with a match, and how many."), false));

        const int MaxContext = 3;

        public string Summarize(ToolArgs args)
        {
            var s = $"grep \"{args.GetString("pattern")?.Replace("\b", @"\b")}\"";
            if (args.GetString("include") is { Length: > 0 } inc) s += $" ({inc})";
            if (args.GetString("path") is { Length: > 0 } p) s += $" in {p}";
            return s;
        }

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            // A word boundary "\b" written without escaping its backslash arrives as a backspace, which no source file has.
            var pattern = args.RequireString("pattern").Replace("\b", @"\b");
            var options = RegexOptions.CultureInvariant | (args.GetBool("ignore_case") ? RegexOptions.IgnoreCase : RegexOptions.None);
            Regex regex;
            string note = "";
            try
            {
                regex = new Regex(pattern, options, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException)
            {
                regex = new Regex(Regex.Escape(pattern), options, TimeSpan.FromSeconds(1));
                note = "(the pattern is not a valid regex, so it was searched as plain text)\n";
            }

            var target = context.ResolvePath(args.GetString("path"));
            var denied = await context.AuthorizeAsync("read", target, $"Search {context.Display(target)}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            List<string> files;
            if (File.Exists(target))
            {
                files = new List<string> { target };
            }
            else if (Directory.Exists(target))
            {
                var include = args.GetString("include")?.Replace('\\', '/').Trim();
                Regex? includeRegex = include is null || include.Length == 0 ? null : Glob.ToRegex(include.TrimStart('/'));
                bool includeNameOnly = include is not null && !include.Contains('/');
                files = context.Walker.EnumerateFiles(target)
                    .Where(f => includeRegex is null || includeRegex.IsMatch(includeNameOnly ? Path.GetFileName(f) : PathUtil.Relative(target, f)))
                    .ToList();
            }
            else
            {
                return ToolResult.Error($"{context.Display(target)} does not exist.");
            }

            int max = Math.Max(1, context.Limits.GrepMaxResults);
            bool filesOnly = args.GetBool("files_only");
            int around = filesOnly ? 0 : Math.Max(0, Math.Min(MaxContext, args.GetInt("context") ?? 0));
            var contents = new ConcurrentDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var results = new ConcurrentBag<(string File, int Line, string Text)>();
            int total = 0;
            int skippedByPermission = 0, skippedBySize = 0;
            Parallel.ForEach(files, new ParallelOptions { CancellationToken = cancellationToken }, (file, state) =>
            {
                if (Volatile.Read(ref total) > max * 20)
                {
                    state.Stop();
                    return;
                }

                // Files the user must approve for reading (.env, keys) are not searched silently.
                if (context.IsInsideRoot(file) && context.Permissions.Evaluate("read", context.Display(file)) != PermissionEffect.Allow)
                {
                    Interlocked.Increment(ref skippedByPermission);
                    return;
                }

                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > context.Limits.MaxFileBytes)
                    {
                        Interlocked.Increment(ref skippedBySize);
                        return;
                    }

                    var bytes = File.ReadAllBytes(file);
                    if (TextFile.LooksBinary(bytes)) return;
                    var lines = TextFile.SplitLines(TextFile.Decode(bytes).Text);
                    for (int i = 0; i < lines.Count; i++)
                    {
                        if (!regex.IsMatch(lines[i])) continue;
                        if (around > 0) contents[file] = lines;
                        Interlocked.Increment(ref total);
                        results.Add((file, i + 1, lines[i]));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
                {
                }
            });

            if (results.IsEmpty)
            {
                return ToolResult.Ok(note + $"No matches for '{pattern}'. " + ToolHelpers.Searched(target, files.Count, context) +
                                     (skippedByPermission > 0 ? $" ({skippedByPermission} protected files not searched)" : "") +
                                     (skippedBySize > 0 ? $" ({skippedBySize} files over {ToolHelpers.FormatSize(context.Limits.MaxFileBytes)} not searched)" : ""));
            }


            var sb = new StringBuilder(note);
            var ordered = results.OrderBy(r => context.Display(r.File), StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Line);
            if (filesOnly)
            {
                var byFile = ordered.GroupBy(r => r.File).ToList();
                foreach (var g in byFile.Take(max)) sb.Append(context.Display(g.Key)).Append(" (").Append(g.Count()).Append(")\n");
                if (byFile.Count > max)
                {
                    sb.Append($"... showing {max} of {byFile.Count} files; narrow with path or include.")
                        .Append(ToolHelpers.NotShown(target, byFile.Select(g => g.Key).ToList(), max, context)).Append('\n');
                }

                if (total > max * 20) sb.Append("(the search stopped early: there are more matches)\n");
            }
            else if (around > 0)
            {
                AppendWithContext(sb, ordered.Take(max).ToList(), contents, around, context);
            }
            else
            {
                foreach (var r in ordered.Take(max))
                {
                    sb.Append(context.Display(r.File)).Append(':').Append(r.Line).Append(": ").Append(Shorten(r.Text.Trim())).Append('\n');
                }
            }

            if (total > max && !filesOnly)
            {
                sb.Append($"... showing {max} of {total}{(total > max * 20 ? "+" : "")} matches; narrow with path or include.")
                    .Append(ToolHelpers.NotShown(target, ordered.Select(r => r.File).ToList(), max, context));
            }

            if (skippedByPermission > 0) sb.Append($"\n({skippedByPermission} protected files were not searched)");
            if (skippedBySize > 0) sb.Append($"\n({skippedBySize} files over {ToolHelpers.FormatSize(context.Limits.MaxFileBytes)} were not searched)");
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        static string Shorten(string text) => text.Length > 200 ? text.Substring(0, 200) + "..." : text;

        /// <summary>
        /// "path:line: text" for a match and "path-line- text" for the lines around it, as grep -C prints them; "--" between parts.
        /// Indentation is kept: these lines are read as code.
        /// </summary>
        static void AppendWithContext(StringBuilder sb, IReadOnlyList<(string File, int Line, string Text)> matches,
            ConcurrentDictionary<string, IReadOnlyList<string>> contents, int around, ToolContext context)
        {
            bool first = true;
            foreach (var group in matches.GroupBy(m => m.File))
            {
                var lines = contents[group.Key];
                var display = context.Display(group.Key);
                var hits = new HashSet<int>(group.Select(m => m.Line));
                int last = 0;
                foreach (var hit in group.Select(m => m.Line))
                {
                    int from = Math.Max(last + 1, hit - around), to = Math.Min(lines.Count, hit + around);
                    if (!first && (last == 0 || from > last + 1)) sb.Append("--\n");
                    first = false;
                    for (int n = from; n <= to; n++)
                    {
                        char mark = hits.Contains(n) ? ':' : '-';
                        sb.Append(display).Append(mark).Append(n).Append(mark).Append(' ').Append(Shorten(lines[n - 1].TrimEnd())).Append('\n');
                    }

                    last = Math.Max(last, to);
                }
            }
        }
    }

    public sealed class OutlineTool : ITool
    {
        public string Name => "outline";

        public string Description =>
            "List the types and members of a C# file with their line ranges, or the C# types in each file of a directory. " +
            "Use it before reading a large file.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("C# file or directory."), true));

        public string Summarize(ToolArgs args) => $"outline {args.GetString("path")}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var full = context.ResolvePath(args.RequireString("path"));
            var display = context.Display(full);
            var denied = await context.AuthorizeAsync("read", full, $"Outline {display}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            if (Directory.Exists(full)) return ToolResult.Ok(OutlineDirectory(full, context, cancellationToken));
            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist.{ToolHelpers.SuggestSimilar(full, context)}");
            if (!SyntaxChecker.IsCSharp(full)) return ToolResult.Error("outline supports C# (.cs) files. Use read or grep for other files.");

            var text = TextFile.Read(full).Text;
            var symbols = CSharpStructure.Collect(CSharpStructure.Parse(text));
            var sb = new StringBuilder($"{display} ({TextFile.SplitLines(text).Count} lines)\n");
            int shown = 0;
            foreach (var s in symbols)
            {
                if (shown++ >= 400)
                {
                    sb.Append("... (outline truncated)\n");
                    break;
                }

                var range = s.StartLine == s.EndLine ? $"{s.StartLine}" : $"{s.StartLine}-{s.EndLine}";
                sb.Append(new string(' ', s.Depth * 2)).Append(s.Signature).Append("  [").Append(range).Append("]\n");
            }

            if (symbols.Count == 0) sb.Append("(no type or member declarations; top-level statements only)");
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        static string OutlineDirectory(string directory, ToolContext context, CancellationToken cancellationToken)
        {
            var files = context.Walker.EnumerateFiles(directory).Where(SyntaxChecker.IsCSharp).ToList();
            if (files.Count == 0) return $"No C# files under {context.Display(directory)}.";
            var sb = new StringBuilder();
            foreach (var file in files.Take(60))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var symbols = CSharpStructure.Collect(CSharpStructure.Parse(TextFile.Read(file).Text));
                    var types = symbols.Where(s => s.IsType).Select(s =>
                    {
                        int members = symbols.Count(m => m.Container.EndsWith(s.Name, StringComparison.Ordinal) && !m.IsType && m.Depth == s.Depth + 1);
                        return $"{s.Kind} {s.Name}" + (members > 0 ? $" ({members} members)" : "");
                    });
                    sb.Append(context.Display(file)).Append(": ").Append(string.Join(", ", types)).Append('\n');
                }
                catch (IOException)
                {
                }
            }

            if (files.Count > 60) sb.Append($"... {files.Count - 60} more C# files; outline a subdirectory.");
            return sb.ToString().TrimEnd();
        }
    }

    public sealed class FindSymbolTool : ITool
    {
        readonly SymbolIndex _index;

        public FindSymbolTool(SymbolIndex index) => _index = index;

        public string Name => "find_symbol";

        public string Description =>
            "Find C# declarations by name across the repository, e.g. \"OrderService\", \"OrderService.Submit\" or \"Submit\". " +
            "Returns file:line, kind and signature.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("name", Schema.String("Symbol name, optionally qualified with its type."), true),
            ("kind", Schema.Enum("Filter by kind.", "any", "type", "method", "property", "field", "ctor", "event"), false),
            ("path", Schema.String("Directory to search (default: repository root). For a folder outside the repository, its full path."), false));

        public string Summarize(ToolArgs args) => $"find_symbol {args.GetString("name")}" + (args.GetString("kind") is { Length: > 0 } k && k != "any" ? $" ({k})" : "");

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var name = args.RequireString("name");
            var scope = context.ResolvePath(args.GetString("path"));
            if (!Directory.Exists(scope)) return ToolResult.Error($"{context.Display(scope)} is not a directory.");
            var denied = await context.AuthorizeAsync("read", scope, $"Search {context.Display(scope)}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            var files = context.Walker.EnumerateFiles(scope).Where(SyntaxChecker.IsCSharp).Take(50_000).ToList();
            _index.Refresh(files, context.Limits.MaxFileBytes, cancellationToken);
            var hits = _index.Search(files, name, args.GetString("kind"), int.MaxValue);
            if (hits.Count == 0) return ToolResult.Ok(Nothing(name, args.GetString("kind"), scope, files, context, cancellationToken));

            int max = Math.Max(1, context.Limits.FindSymbolMaxResults);
            var sb = new StringBuilder();
            foreach (var h in hits.Take(max))
            {
                var e = h.Entry;
                sb.Append(context.Display(h.File)).Append(':').Append(e.Line);
                if (e.EndLine != e.Line) sb.Append('-').Append(e.EndLine);
                sb.Append("  ").Append(e.Kind).Append("  ").Append(e.Signature);
                if (e.Container.Length > 0) sb.Append("   (in ").Append(e.Container).Append(')');
                sb.Append('\n');
            }

            if (hits.Count > max)
            {
                sb.Append($"... showing {max} of {hits.Count} declarations; narrow with a longer name, kind or path.")
                    .Append(ToolHelpers.NotShown(scope, hits.Select(h => h.File).ToList(), max, context));
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        /// <summary>What a search without a hit left out, so that the model does not take it for "there is no such class".</summary>
        string Nothing(string name, string? kind, string scope, IReadOnlyList<string> files, ToolContext context, CancellationToken cancellationToken)
        {
            var text = $"No C# declarations match '{name}'. " + ToolHelpers.Searched(scope, files.Count, context) + " Or try a shorter name or grep.";
            int large = files.Count(f => ToolHelpers.IsLarger(f, context.Limits.MaxFileBytes));
            if (large > 0) text += $" ({large} files over {ToolHelpers.FormatSize(context.Limits.MaxFileBytes)} were not searched)";

            var skipped = context.Walker.EnumerateSkipped(scope).Take(ToolHelpers.MaxSkippedFiles).Where(SyntaxChecker.IsCSharp).Take(3000).ToList();
            _index.Refresh(skipped, context.Limits.MaxFileBytes, cancellationToken);
            var hits = _index.Search(skipped, name, kind, int.MaxValue).Where(h => h.Score >= 90).Take(5);
            return text + ToolHelpers.OnlySkipped(hits.Select(h => $"{context.Display(h.File)}:{h.Entry.Line} {h.Entry.Kind} {h.Entry.Name}").ToList());
        }
    }

    internal static class ToolHelpers
    {
        /// <summary>How many of the files that searches leave out are looked at after a search without a hit.</summary>
        public const int MaxSkippedFiles = 50_000;

        /// <summary>
        /// Where a search without a hit looked, and how to look elsewhere. A bare "no matches" reads as "it does not exist", also
        /// when the class is in the project next to the opened folder.
        /// </summary>
        public static string Searched(string place, int? files, ToolContext context)
        {
            var count = files is int n ? $"{n} files in " : "";
            if (File.Exists(place)) return $"Searched {context.Display(place)} only.";
            if (!context.IsInsideRoot(place)) return $"Searched {count}{context.Display(place)} only.";
            if (!place.Equals(context.Root, PathUtil.Comparison)) return $"Searched {count}{context.Display(place)} only; without path the whole repository is searched.";
            return $"Searched {count}the repository {PathUtil.ToSlash(context.Root)} only, not other folders. " +
                   "If it can be in another folder, such as a second project, search again with path set to the full path of that folder.";
        }

        /// <summary>The matches among the files that searches leave out; empty when there are none.</summary>
        public static string OnlySkipped(IReadOnlyCollection<string> found) =>
            found.Count == 0 ? "" : "\nFound only in files that searches leave out (bin, obj, .gitignore): " + string.Join(", ", found) + ". read opens them by path.";

        /// <summary>
        /// The folders of the matches that a cut result does not show, with their numbers: results are in order, so a whole
        /// project can be missing from the first ones. Empty when all matches are in one folder.
        /// </summary>
        /// <param name="files">The file of every match, in the order they are shown.</param>
        public static string NotShown(string place, IReadOnlyList<string> files, int shown, ToolContext context)
        {
            if (!Directory.Exists(place)) return "";
            var paths = files.Select(f => PathUtil.Relative(place, f).Split('/')).ToList();
            int common = 0;
            while (paths.All(p => p.Length > common + 1 && p[common].Equals(paths[0][common], PathUtil.Comparison))) common++;
            var folders = paths.Select(p => string.Join("/", p.Take(Math.Min(common + 1, p.Length - 1)))).ToList();
            if (folders.Distinct(PathUtil.Comparer).Count() < 2) return "";

            var hidden = folders.Skip(shown).GroupBy(f => f, PathUtil.Comparer).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
            var list = hidden.Take(8).Select(g => $"{context.Display(PathUtil.Normalize(Path.Combine(place, g.Key)))} ({g.Count()})");
            return " Not shown: " + string.Join(", ", list) + (hidden.Count > 8 ? $" and {hidden.Count - 8} more folders" : "") + ".";
        }

        public static bool IsLarger(string file, long bytes)
        {
            try
            {
                return new FileInfo(file).Length > bytes;
            }
            catch (IOException)
            {
                return false;
            }
        }

        /// <summary>"Did you mean" for wrong paths: files with the same name elsewhere in the repository.</summary>
        public static string SuggestSimilar(string missingPath, ToolContext context)
        {
            var name = Path.GetFileName(missingPath);
            if (string.IsNullOrEmpty(name)) return "";
            var matches = new List<string>();
            int scanned = 0;
            foreach (var file in context.Walker.EnumerateFiles(context.Root))
            {
                if (++scanned > 50_000 || matches.Count >= 5) break;
                if (string.Equals(Path.GetFileName(file), name, StringComparison.OrdinalIgnoreCase)) matches.Add(context.Display(file));
            }

            return matches.Count == 0
                ? $" No file of the repository {PathUtil.ToSlash(context.Root)} has this name; one in another folder needs its full path."
                : " Did you mean: " + string.Join(", ", matches) + "?";
        }

        public static string FormatSize(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            _ => $"{bytes / (1024.0 * 1024):0.#} MB",
        };
    }
}
