using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Files;
using NexaCoder.Core.Files.Sqlite;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools.Excel;
using NexaCoder.Tools.Sqlite;
using NexaCoder.Tools.Word;

namespace NexaCoder.Tools
{
    public sealed class ReadTool : ITool
    {
        /// <summary>A file up to this long is shown whole when its text is not in the conversation: in parts it takes several calls to see it.</summary>
        const int ShortFileLines = 200;

        /// <summary>A read does not wait longer than this for what the code is connected with; a large repository is indexed the first time.</summary>
        internal static readonly TimeSpan ConnectedTimeLimit = HintTime.Seconds(5);

        readonly SymbolIndex? _index;

        /// <param name="index">For the connected code under a C# file (agent.connectedCode); null: none.</param>
        public ReadTool(SymbolIndex? index = null) => _index = index;

        public string Name => "read";

        public string Description =>
            "Read a text file with line numbers, or list a directory. For large files use offset/limit, " +
            "or symbol to read one C# type or member (\"Type.Member\"). Word documents (.docx, .doc) are shown as text, Excel workbooks (.xlsx, with their drawings) and SQLite databases (.db) as tables. For TSV or sparse spreadsheet text, use view=table and follow nextRow, or view=raw for physical lines. For generic document evidence use view=document-evidence with sourceRevision on continuation. For scenario evidence use view=scenario, then validate_scenario before canonical tb_validate_draft.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("File or directory path, relative to the repository root."), true),
            ("offset", Schema.Integer("First line, or logical row in TSV table/scenario views (1-based)."), false),
            ("limit", Schema.Integer("Maximum lines or logical rows to read."), false),
            ("symbol", Schema.String("C# type or member to read instead of a line range."), false),
            ("sheet", Schema.String("Excel: sheet or range, e.g. \"Sheet1\" or \"Sheet1!C5:H40\" (default: the first sheet). SQLite: table (default: list the tables)."), false),
            ("view", Schema.String("Excel: diagram. XLSX/PDF/TXT/TSV/MD: document-evidence (generic sparse provenance); TSV/TXT: table, raw, scenario, validate_scenario."), false),
            ("headerRow", Schema.Integer("Scenario: row with EQP/PLC, HCM and TC headings."), false),
            ("sourceRevision", Schema.String("Document evidence or TSV/TXT: exact sourceRevision from previous page; refuse changed files."), false),
            ("profileJson", Schema.String("validate_scenario: complete candidate JSON."), false),
            ("scenario", Schema.String("validate_scenario: exact candidate scenario ID."), false),
            ("mode", Schema.String("validate_scenario: exact candidate mode ID."), false),
            ("participants", new JsonObject { ["type"] = "object", ["description"] = "validate_scenario: EQP,HCM,TC to exact candidate IDs." }, false),
            ("include_images", Schema.Boolean("Excel: also describe the pictures in the sheet."), false));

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

            if (context.Refused(full) is { } refused) return ToolResult.Ok(Editing.FileWriter.ShowRefused(display, refused, args.GetInt("offset"), args.GetInt("limit"), MaxChars(context)));
            if (!File.Exists(full)) return ToolResult.Error($"{display} does not exist.{ToolHelpers.SuggestSimilar(full, context)}");

            var denied = await context.AuthorizeAsync("read", full, $"Read {display}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            if (args.GetString("view")=="document-evidence")
                return DocumentEvidenceView.Page(full,args,Math.Min(MaxChars(context),context.Limits.ToolOutputMaxChars),cancellationToken,context.Limits.MaxFileBytes);
            if (Workbook.IsWorkbook(full))
            {
                var where = args.GetString("sheet") is { Length: > 0 } sheet ? sheet : args.GetString("symbol");
                return WorkbookText.Read(full, display, where, args.GetInt("offset"), args.GetInt("limit"), context.Limits, cancellationToken, args.GetString("view"), args.GetBool("include_images"), MaxChars(context));
            }

            if (WordText.IsDocument(full))
            {
                if (context.Permissions.IsolationBlocks(PermissionEngine.CommandAction))
                {
                    var isolationRefused = await context.Permissions.RequestAsync(new PermissionRequest(PermissionEngine.CommandAction, display, "Word automation", null), cancellationToken);
                    return ToolResult.Error(isolationRefused.Reason ?? PermissionEngine.IsolationUnavailableReason);
                }
                return await Task.Run(() => WordText.Read(full, display, args.GetInt("offset"), args.GetInt("limit"), context.Limits, MaxChars(context), cancellationToken), cancellationToken);
            }

            if (ImageFile.IsImage(full)) return ToolResult.Error($"{display} is a picture, and this tool reads text. The user can attach it to a request with @{display}.");
            if (SqliteFile.CanOpen(full))
            {
                var table = args.GetString("sheet") is { Length: > 0 } sheet ? sheet : args.GetString("table") ?? args.GetString("symbol");
                return await Task.Run(() => DatabaseText.Read(full, display, table, args.GetInt("offset"), args.GetInt("limit"), context.Limits, MaxChars(context), cancellationToken), cancellationToken);
            }

            var info = new FileInfo(full);
            if (info.Length > context.Limits.MaxFileBytes)
            {
                return ToolResult.Error($"{display} is too large ({info.Length:N0} bytes). Use grep to find the lines you need, then read with offset/limit.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var bytes = File.ReadAllBytes(full);
            if (TextFile.LooksBinary(bytes)) return ToolResult.Error($"{display} is a binary file.");
            var decoded = TextFile.Decode(bytes);
            var text = decoded.Text;
            // Preserve the file's actual line endings inside quoted cells, not the normalized edit representation.
            var tableResult = TryReadDelimitedFile(full, display, bytes, decoded, args, context, cancellationToken);
            if (tableResult is not null)
            {
                // Summary and validation attestations do not show source cells and must not unlock an edit.
                if (!tableResult.IsError && args.GetString("view") is not ("scenario" or "validate_scenario"))
                {
                    context.Tracker.Record(full, bytes);
                    context.Tracker.Shown(full);
                }
                return tableResult;
            }
            bool first = !context.Tracker.IsShown(full);
            context.Tracker.Record(full, bytes);
            context.Tracker.Shown(full);
            int maxChars = MaxChars(context);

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
                    var elsewhere = await DeclaredElsewhere.FindAsync(_index, context, full, symbol, symbols, cancellationToken);
                    if (elsewhere.Count > 0 && elsewhere.All(h => PathUtil.Comparer.Equals(h.File, elsewhere[0].File)))
                    {
                        var there = await ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = elsewhere[0].File, ["symbol"] = symbol }), context, cancellationToken);
                        if (there.IsError) return there;
                        context.Stats.Count(AgentStats.ReadElsewhere);
                        return there with { Output = $"[{symbol} is not in {display}, but in {context.Display(elsewhere[0].File)}]\n{there.Output}" };
                    }

                    var where = await DeclaredElsewhere.DescribeAsync(_index, context, full, symbol, elsewhere, cancellationToken);
                    return ToolResult.Error($"No declaration named '{symbol}' in {display}. {(where is null ? "" : where + " ")}Declared: {CSharpStructure.Brief(symbols)}");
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
                    lines.Sum(x => Math.Min(x.Length, context.Limits.LineMaxChars) + 7) <= maxChars)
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
                if (chars + formatted.Length > maxChars && i > start) break;
                body.Append(formatted);
                chars += formatted.Length;
                end = i;
            }

            if (first && SyntaxChecker.IsCSharp(full) && CompiledFiles.Of(context).IsLeftOut(full)) note += $" [{CompiledFiles.Mark} of this repository; it is no part of the program]";
            var sb = new StringBuilder($"{display} (lines {start}-{end} of {lines.Count}){note}\n");
            sb.Append(body);
            if (end < lines.Count && string.IsNullOrWhiteSpace(symbol))
            {
                sb.Append($"... {lines.Count - end} more lines. Continue with offset={end + 1}");
                sb.Append(SyntaxChecker.IsCSharp(full) && start == 1 ? ", or use outline to see the structure." : ".");
            }

            var connected = SyntaxChecker.IsCSharp(full) ? await ConnectedAsync(context, full, text, start, end, cancellationToken) : null;
            return ToolResult.Ok(sb.ToString().TrimEnd() + (connected is null ? "" : "\n\n" + connected));
        }

        static ToolResult? TryReadDelimitedFile(string full, string display, byte[] bytes, TextFileContent decoded, ToolArgs args,
            ToolContext context, CancellationToken token)
        {
            string extension = Path.GetExtension(full);
            bool tsv = extension.Equals(".tsv", StringComparison.OrdinalIgnoreCase);
            bool txt = extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);
            string? view = args.GetString("view");
            bool explicitTable = view is "table" or "scenario" or "validate_scenario";
            if (!tsv && !txt)
                return explicitTable ? ToolResult.Error("Table/scenario views require a TSV or TXT file.") : null;
            bool hasSymbol = !string.IsNullOrWhiteSpace(args.GetString("symbol"));
            if (explicitTable && hasSymbol) return ToolResult.Error("Choose a table view or a symbol, not both.");
            // Explicit physical line requests (including edits) keep the existing read behavior.
            if (!explicitTable && (args.Raw.ContainsKey("view") || args.Raw.ContainsKey("offset") ||
                args.Raw.ContainsKey("limit") || hasSymbol)) return null;
            if (!explicitTable && (decoded.Text.IndexOf('\t') < 0 || decoded.Text.IndexOf('\n') < 0)) return null;

            ClipboardTable? table;
            try
            {
                var encoding = Encoding.GetEncoding(decoded.Format.Encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                int bom = decoded.Format.Bom ? decoded.Format.Encoding.GetPreamble().Length : 0;
                table = ClipboardTable.TryParse(encoding.GetString(bytes, bom, bytes.Length - bom));
            }
            catch (DecoderFallbackException) { table = null; }
            token.ThrowIfCancellationRequested();
            if (table is null)
                return explicitTable ? ToolResult.Error("Cannot read as a bounded rectangular TSV table. Use view=raw for physical lines or correct the file.") : null;

            // TXT may be ordinary tab-indented text. Only automatically compact a long, mostly empty rectangle.
            if (!explicitTable && !tsv && (!ClipboardTable.IsLargeCandidate(decoded.Text) && table.RowCount < 100 ||
                table.RowCount < 32 || 2L * table.NonEmptyCells > (long)table.RowCount * table.ColumnCount)) return null;

            string revision = decoded.SourceHash ?? BackupStore.HashBytes(bytes);
            if (args.Raw.ContainsKey("sourceRevision") && !string.Equals(args.GetString("sourceRevision"), revision, StringComparison.OrdinalIgnoreCase))
                return ToolResult.Error("TSV source changed or sourceRevision does not match. Restart the table read at the first row.");

            view ??= "table";
            int start = args.Raw.ContainsKey("offset") ? args.GetInt("offset") ?? 0 : view == "table" ? 1 : (args.GetInt("headerRow") ?? 0) + 1;
            int count = args.Raw.ContainsKey("limit") ? args.GetInt("limit") ?? 0 : Math.Min(ClipboardTable.MaxPageRows, Math.Max(1, context.Limits.ReadMaxLines));
            int budget = Math.Min(MaxChars(context), Math.Min(context.Limits.ToolOutputMaxChars, Math.Max(1000, context.Config.Llm.ContextWindow / 2)));
            string header = FormattableString.Invariant($"{display} (logical TSV rows, not physical line numbers) sourceRevision={revision}\n") +
                "Continue with view=" + view + ", offset=nextRow, same header/options and sourceRevision. Use view=raw for physical lines/editing.\n";
            int pageBudget = Math.Min(ClipboardTable.MaxPageChars, budget - header.Length);
            if (pageBudget < 1000) return ToolResult.Error("Configured output limit is too small for a complete TSV page.");
            try
            {
                string result = ClipboardTables.RenderPage(table, args, view == "table" ? "raw" : view, start, count, pageBudget, fileSource: true);
                return result.Length > pageBudget ? ToolResult.Error("TSV result exceeds the configured output limit.") : ToolResult.Ok(header + result);
            }
            catch (System.Text.Json.JsonException) { return ToolResult.Error("Invalid candidate JSON."); }
            catch (ArgumentException ex) { return ToolResult.Error(ex.Message); }
            catch (InvalidOperationException ex) { return ToolResult.Error(ex.Message); }
        }

        /// <summary>One read takes no more than about a third of a small context window: with more, it pushes out what it is needed with.</summary>
        static int MaxChars(ToolContext context) => Math.Min(context.Limits.ReadMaxBytes, Math.Max(4000, context.Config.Llm.ContextWindow));

        async Task<string?> ConnectedAsync(ToolContext context, string full, string text, int first, int last, CancellationToken cancellationToken)
        {
            if (_index is not { } index || !ConnectedCode.IsOn(context.Config)) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ConnectedTimeLimit);
            try
            {
                return await Task.Run(() => ConnectedCode.Describe(index, context, full, text, first, last, limit.Token), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null; // what was indexed so far is there for the next read
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                return null; // a help only
            }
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
            var others = ToolHelpers.Others(baseDir, context);
            var referenced = new Lazy<ToolHelpers.OtherPlaces>(() => ToolHelpers.Referenced(baseDir, others, context, cancellationToken));
            var found = new List<(string Path, DateTime Time)>();
            var place = baseDir;
            foreach (var folder in ToolHelpers.PlacesOf(baseDir, others, referenced))
            {
                place = folder;
                foreach (var file in context.Walker.Files(folder))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var candidate = nameOnly ? Path.GetFileName(file.Path) : PathUtil.Below(folder, file.Path);
                    if (regex.IsMatch(candidate)) found.Add((file.Path, file.ModifiedUtc));
                }

                if (found.Count > 0) break;
            }

            if (found.Count == 0)
            {
                var skipped = context.Walker.EnumerateSkipped(baseDir).Take(ToolHelpers.MaxSkippedFiles)
                    .Where(f => regex.IsMatch(nameOnly ? Path.GetFileName(f) : PathUtil.Relative(baseDir, f))).Take(5).Select(context.Display).ToList();
                return ToolResult.Ok($"No files match '{pattern}'. " + ToolHelpers.Searched(baseDir, null, context, others.With(referenced.Value)) + ToolHelpers.NotLookedIn(baseDir, referenced.Value, context) + ToolHelpers.OnlySkipped(skipped) +
                    ToolHelpers.TypeInOtherFile(pattern.Substring(pattern.LastIndexOfAny(new[] { '/', '\\' }) + 1), context));
            }

            int max = Math.Max(1, context.Limits.GlobMaxResults);
            var sb = new StringBuilder(ToolHelpers.FoundIn(place, baseDir, context));
            var newest = found.OrderByDescending(f => f.Time).Select(f => f.Path).ToList();
            foreach (var path in newest.Take(max)) sb.Append(context.Display(path)).Append('\n');
            if (found.Count > max) sb.Append($"... showing {max} of {found.Count} files; narrow the pattern or path.").Append(ToolHelpers.NotShown(place, newest, max, context));
            return ToolResult.Ok(sb.ToString().TrimEnd() + ToolHelpers.AlsoThere(place, others, context));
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
            string expression = pattern, note = "";
            try
            {
                _ = new Regex(pattern);
            }
            catch (ArgumentException)
            {
                expression = Regex.Escape(pattern);
                note = "(the pattern is not a valid regex, so it was searched as plain text)\n";
            }

            var (path, wild) = SplitWildcard(args.GetString("path"));
            var target = context.ResolvePath(path);
            var denied = await context.AuthorizeAsync("read", target, $"Search {context.Display(target)}", null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);

            if (!File.Exists(target) && !Directory.Exists(target)) return ToolResult.Error($"{context.Display(target)} does not exist.");
            var include = args.GetString("include")?.Replace('\\', '/').Trim();
            if (string.IsNullOrEmpty(include)) include = wild;
            Regex? includeRegex = include is null || include.Length == 0 ? null : Glob.ToRegex(include.TrimStart('/'));
            bool includeNameOnly = include is not null && !include.Contains('/');
            List<string> FilesOf(string place) => File.Exists(place)
                ? new List<string> { place }
                : context.Walker.EnumerateFiles(place)
                    .Where(f => includeRegex is null || includeRegex.IsMatch(includeNameOnly ? Path.GetFileName(f) : PathUtil.Below(place, f)))
                    .ToList();

            // Without a match: the other folders of the request, those of referenced projects, then all of them without regard to case.
            var others = ToolHelpers.Others(target, context);
            var referenced = new Lazy<ToolHelpers.OtherPlaces>(() => ToolHelpers.Referenced(target, others, context, cancellationToken));
            var files = new Dictionary<string, List<string>>(PathUtil.Comparer);
            var left = new List<string>();
            foreach (bool ignoreCase in args.GetBool("ignore_case") ? new[] { true } : new[] { false, true })
            {
                if (ignoreCase && !args.GetBool("ignore_case") && !pattern.Any(char.IsLetter)) break;
                var regex = new Regex(expression, RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromSeconds(1));
                left.Clear();
                foreach (var place in ToolHelpers.PlacesOf(target, others, referenced))
                {
                    if (!files.ContainsKey(place)) files[place] = FilesOf(place);
                    var (found, notSearched) = Search(regex, place, files[place], args, context, cancellationToken);
                    if (notSearched.Length > 0 && !left.Contains(notSearched)) left.Add(notSearched);
                    if (found is null) continue;
                    var caseNote = ignoreCase && !args.GetBool("ignore_case") ? "(no match with these upper and lower case letters; without regard to case:)\n" : "";
                    return ToolResult.Ok(note + caseNote + ToolHelpers.FoundIn(place, target, context) + found + (notSearched.Length > 0 ? "\n" + notSearched : "") + ToolHelpers.AlsoThere(place, others, context));
                }
            }

            return ToolResult.Ok(note + $"No matches for '{pattern}'. " + ToolHelpers.Searched(target, files.Values.Sum(f => f.Count), context, others.With(referenced.Value)) +
                                 string.Concat(left.Select(l => " " + l)) + ToolHelpers.NotLookedIn(target, referenced.Value, context));
        }

        /// <summary>"tests/Shop.Tests/*.cs" as path: the folder, and the rest as what include would be. Null when there is no wildcard, or it takes in all files.</summary>
        static (string? Folder, string? Include) SplitWildcard(string? path)
        {
            int at = path is null ? -1 : path.IndexOfAny(new[] { '*', '?' });
            if (at < 0) return (path, null);
            int cut = path!.LastIndexOfAny(new[] { '/', '\\' }, at) + 1;
            var rest = path.Substring(cut).Replace('\\', '/').Trim('"', '\'', ' ');
            return (cut == 0 ? "" : path.Substring(0, cut), rest.Trim('*', '/').Length == 0 ? null : rest);
        }

        /// <summary>The matches as text, or null when there are none; and a note about the files that were left out.</summary>
        static (string? Found, string NotSearched) Search(Regex regex, string target, List<string> files, ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            int max = Math.Max(1, context.Limits.GrepMaxResults);
            bool filesOnly = args.GetBool("files_only");
            int around = filesOnly ? 0 : Math.Max(0, Math.Min(MaxContext, args.GetInt("context") ?? 0));
            var contents = new ConcurrentDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var results = new ConcurrentBag<(string File, int Line, string Text)>();
            int total = 0;
            int skippedByPermission = 0, skippedBySize = 0, unreadable = 0;
            bool leavePrivate = !context.IsInsideRoot(target) && !context.IsHandedOver(target) && !context.Permissions.IsPrivate(PathUtil.ToSlash(target));
            Parallel.ForEach(files, new ParallelOptions { CancellationToken = cancellationToken }, (file, state) =>
            {
                if (Volatile.Read(ref total) > max * 20)
                {
                    state.Stop();
                    return;
                }

                // Files the user must approve for reading (.env, keys) are not searched silently.
                bool inside = PathUtil.IsBelow(context.Root, file);
                if ((inside || !file.Equals(target, PathUtil.Comparison)) &&
                    (context.Permissions.Evaluate("read", inside ? PathUtil.Below(context.Root, file) : PathUtil.ToSlash(file)) != PermissionEffect.Allow ||
                     (leavePrivate && context.Permissions.IsPrivate(PathUtil.ToSlash(file)))))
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
                    Interlocked.Increment(ref unreadable);
                }
            });

            var parts = new List<string>();
            if (skippedByPermission > 0) parts.Add($"{skippedByPermission} protected files");
            if (skippedBySize > 0) parts.Add($"{skippedBySize} files over {ToolHelpers.FormatSize(context.Limits.MaxFileBytes)}");
            if (unreadable > 0) parts.Add($"{unreadable} files that could not be read or took too long");
            var notSearched = parts.Count == 0 ? "" : $"(not searched: {string.Join(", ", parts)})";
            if (results.IsEmpty) return (null, notSearched);

            // What is no part of the program comes last, and is said: a match there is easily taken for the code that runs.
            var sb = new StringBuilder();
            var compiled = results.Any(r => SyntaxChecker.IsCSharp(r.File)) ? CompiledFiles.Of(context) : null;
            var leftOut = compiled is null ? new HashSet<string>() : new HashSet<string>(results.Select(r => r.File).Distinct(PathUtil.Comparer).Where(compiled.IsLeftOut), PathUtil.Comparer);
            var ordered = results.OrderBy(r => leftOut.Contains(r.File)).ThenBy(r => context.Display(r.File), StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Line);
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

            if (leftOut.Count > 0) notSearched = $"({results.Count(r => leftOut.Contains(r.File))} of the matches are in files that no project compiles, so they are no part of the program: {compiled!.Describe(leftOut, context.Display)})" + (notSearched.Length > 0 ? "\n" + notSearched : "");
            if (total > max && !filesOnly)
            {
                sb.Append($"... showing {max} of {total}{(total > max * 20 ? "+" : "")} matches; narrow with path or include.")
                    .Append(ToolHelpers.NotShown(target, ordered.Select(r => r.File).ToList(), max, context));
            }

            return (sb.ToString().TrimEnd(), notSearched);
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
            if (files.Count == 0)
            {
                var skipped = context.Walker.EnumerateSkipped(directory).Take(ToolHelpers.MaxSkippedFiles).Where(SyntaxChecker.IsCSharp).Take(5).Select(context.Display).ToList();
                return $"No C# files under {context.Display(directory)}." + ToolHelpers.OnlySkipped(skipped);
            }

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

            if (files.Count > 60) sb.Append($"... {files.Count - 60} more C# files; outline a subdirectory.").Append(ToolHelpers.NotShown(directory, files, 60, context));
            return sb.ToString().TrimEnd();
        }
    }

    public sealed class FindSymbolTool : ITool
    {
        readonly SymbolIndex _index;

        public FindSymbolTool(SymbolIndex index) => _index = index;

        public string Name => "find_symbol";

        public string Description =>
            "Find C# declarations by name across the repository: a type, a member, or \"Type.Member\". " +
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

            var others = ToolHelpers.Others(scope, context);
            var compiled = new Lazy<CompiledFiles>(() => CompiledFiles.Of(context));
            var sources = new Dictionary<string, List<string>>(PathUtil.Comparer);
            List<string> SourcesOf(string place)
            {
                if (sources.TryGetValue(place, out var known)) return known;
                var files = context.Walker.EnumerateFiles(place).Where(SyntaxChecker.IsCSharp).Take(ToolHelpers.MaxSources).ToList();
                _index.Refresh(files, context.Limits.MaxFileBytes, cancellationToken);
                return sources[place] = files;
            }

            // Without a hit: the whole repository when only a part was asked for, the other folders of the request, and then the
            // name without the kind and without what stands before it ("ShopA.OrderValidator" of a class in namespace ShopB).
            var kind = args.GetString("kind");
            var places = others.Searched.Prepend(scope).ToList();
            if (!scope.Equals(context.Root, PathUtil.Comparison)) places.Add(context.Root);
            var referenced = new Lazy<ToolHelpers.OtherPlaces>(() => ToolHelpers.Referenced(context.IsInsideRoot(scope) ? context.Root : scope, others, context, cancellationToken));
            var tries = new List<(string Name, string? Kind, string Note, int MinScore)> { (name, kind, "", 1) };
            if (kind is { Length: > 0 } && kind != "any") tries.Add((name, null, $"(nothing of the kind {kind}; of any kind:)\n", 90));
            var (container, last) = CSharpStructure.SplitQuery(name);
            if (container is not null) tries.Add((last, null, $"(no '{name}'; declarations named {last}:)\n", 90));
            foreach (var (wanted, ofKind, note, minScore) in tries)
            {
                foreach (var place in places.Concat(ToolHelpers.Late(() => referenced.Value.Searched)))
                {
                    var hits = _index.Search(SourcesOf(place), wanted, ofKind, int.MaxValue).Where(h => h.Score >= minScore).ToList();
                    if (hits.Count == 0) continue;
                    if (hits.Any(h => compiled.Value.IsLeftOut(h.File))) hits = hits.OrderByDescending(h => h.Score).ThenBy(h => compiled.Value.IsLeftOut(h.File)).ToList();
                    var text = note + ToolHelpers.FoundIn(place, scope, context) + Describe(hits, Math.Max(1, context.Limits.FindSymbolMaxResults), place, context, compiled.Value);
                    if (!place.Equals(scope, PathUtil.Comparison)) return ToolResult.Ok(text);

                    // The same name in the other project is what a comparison is about.
                    foreach (var other in others.Searched)
                    {
                        var there = _index.Search(SourcesOf(other), wanted, ofKind, int.MaxValue).Where(h => h.Score >= 90).ToList();
                        var why = context.IsHandedOver(other) ? "which the user opened too" : "which the request also names";
                        if (there.Count > 0) text += $"\nIn {context.Display(other)}, {why}:\n" + Describe(there, MaxFromOthers, other, context);
                        else text += $"\n(Nothing named {wanted} in {context.Display(other)}, {why}.)";
                    }

                    return ToolResult.Ok(text + ToolHelpers.AlsoThere(place, new ToolHelpers.OtherPlaces(Array.Empty<string>(), others.NotSearched), context));
                }
            }

            var all = places.Concat(referenced.Value.Searched).SelectMany(SourcesOf).Distinct(PathUtil.Comparer).ToList();
            return ToolResult.Ok(Nothing(name, last, kind, scope, all, others.With(referenced.Value), context, cancellationToken) + ToolHelpers.NotLookedIn(scope, referenced.Value, context));
        }

        const int MaxFromOthers = 10;

        static string Describe(List<SymbolIndex.Hit> hits, int max, string place, ToolContext context, CompiledFiles? compiled = null)
        {
            var sb = new StringBuilder();
            foreach (var h in hits.Take(max))
            {
                var e = h.Entry;
                sb.Append(context.Display(h.File)).Append(':').Append(e.Line);
                if (e.EndLine != e.Line) sb.Append('-').Append(e.EndLine);
                sb.Append("  ").Append(e.Kind).Append("  ").Append(e.Signature);
                if (e.Container.Length > 0) sb.Append("   (in ").Append(e.Container).Append(')');
                if (compiled?.IsLeftOut(h.File) == true) sb.Append("   (").Append(CompiledFiles.Mark).Append(')');
                sb.Append('\n');
            }

            if (hits.Count > max)
            {
                sb.Append($"... showing {max} of {hits.Count} declarations; narrow with a longer name, kind or path.")
                    .Append(ToolHelpers.NotShown(place, hits.Select(h => h.File).ToList(), max, context));
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>What a search without a hit left out, so that the model does not take it for "there is no such class".</summary>
        string Nothing(string name, string last, string? kind, string scope, IReadOnlyList<string> files, ToolHelpers.OtherPlaces others, ToolContext context, CancellationToken cancellationToken)
        {
            // A miss in a part of the repository has looked in all of it.
            var searched = context.IsInsideRoot(scope) ? context.Root : scope;
            var text = $"No C# declarations match '{name}'. " + ToolHelpers.Searched(searched, files.Count, context, others) + " Or try a shorter name or grep.";
            var similar = NameSimilarity.Closest(last, files.SelectMany(f => _index.Entries(f)).Select(e => e.Name), 5, 0.6);
            if (similar.Count > 0) text += " Similar names: " + string.Join(", ", similar) + ".";
            if (files.Count >= ToolHelpers.MaxSources) text += $" (only the first {ToolHelpers.MaxSources} C# files were searched)";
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
        /// <summary>The result of a change with the places that set the same property and were not read yet (see <see cref="ConnectedCode.SetElsewhere"/>).</summary>
        public static async Task<ToolResult> WithSettersAsync(ToolResult result, SymbolIndex? index, ToolContext context, string full, string before, string after, CancellationToken cancellationToken)
        {
            if (result.IsError || index is null || context.Previews is not null || !SyntaxChecker.IsCSharp(full) || !ConnectedCode.IsOn(context.Config)) return result;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ReadTool.ConnectedTimeLimit);
            try
            {
                var places = await Task.Run(() => ConnectedCode.SetElsewhere(index, context, full, before, after, limit.Token), limit.Token).ConfigureAwait(false);
                return places is null ? result : result with { Output = result.Output.TrimEnd('\n') + "\n[note] " + places };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return result; // a help only
            }
        }

        /// <summary>How many of the files that searches leave out are looked at after a search without a hit.</summary>
        public const int MaxSkippedFiles = 50_000;

        /// <summary>How many C# files a search looks at.</summary>
        public const int MaxSources = 50_000;

        /// <summary>
        /// Whether what a search over the whole folder finds in this file may be shown: not when a rule is stricter about the file
        /// than about the folder, which the search itself was allowed for.
        /// </summary>
        public static bool MayShow(ToolContext context, string file) => context.Permissions.Evaluate("read", context.Display(file)) switch
        {
            PermissionEffect.Allow => true,
            PermissionEffect.Ask => context.Permissions.Evaluate("read", ".") == PermissionEffect.Ask,
            _ => false,
        };

        /// <summary>
        /// The folders outside the opened one that the request names: those a search looks in too, and those it must ask about.
        /// Those of referenced projects are known only once nothing was found.
        /// </summary>
        public sealed record OtherPlaces(IReadOnlyList<string> Searched, IReadOnlyList<string> NotSearched)
        {
            public OtherPlaces With(OtherPlaces referenced) => new(Searched.Concat(referenced.Searched).ToList(), NotSearched);
        }

        /// <summary>Where to look, one after the other until something is found; the last ones are worked out only then.</summary>
        public static IEnumerable<string> PlacesOf(string place, OtherPlaces others, Lazy<OtherPlaces> referenced) =>
            others.Searched.Prepend(place).Concat(Late(() => referenced.Value.Searched));

        public static IEnumerable<string> Late(Func<IEnumerable<string>> places)
        {
            foreach (var place in places()) yield return place;
        }

        /// <summary>The folders of referenced projects, for a search of the whole repository that found nothing so far.</summary>
        public static OtherPlaces Referenced(string place, OtherPlaces others, ToolContext context, CancellationToken cancellationToken)
        {
            if (!place.Equals(context.Root, PathUtil.Comparison)) return new OtherPlaces(Array.Empty<string>(), Array.Empty<string>());
            var all = RequestFolders.Referenced(context, cancellationToken).Where(f => !others.Searched.Concat(others.NotSearched).Any(o => PathUtil.IsUnder(o, f))).ToList();
            return new OtherPlaces(all.Where(f => RequestFolders.MayRead(context, f)).ToList(), all.Where(f => !RequestFolders.MayRead(context, f)).ToList());
        }

        /// <summary>For a search without a hit: referenced projects it could not look in, and folders that could not be listed.</summary>
        public static string NotLookedIn(string place, OtherPlaces referenced, ToolContext context)
        {
            var text = referenced.NotSearched.Count == 0 ? "" : $" The projects here refer to {string.Join(", ", referenced.NotSearched.Select(PathUtil.ToSlash))}, not searched either: give that as path.";
            var unreadable = context.Walker.UnreadableUnder(place);
            if (unreadable.Count > 0) text += $" ({unreadable.Count} folders could not be read: {string.Join(", ", unreadable.Take(3).Select(context.Display))}{(unreadable.Count > 3 ? ", ..." : "")})";
            return text;
        }

        /// <summary>For a search of the whole repository; one that was given a path stays there.</summary>
        public static OtherPlaces Others(string place, ToolContext context)
        {
            var all = place.Equals(context.Root, PathUtil.Comparison) ? context.Others.List.Where(Directory.Exists).ToList() : new List<string>();
            return new OtherPlaces(all.Where(f => RequestFolders.MayRead(context, f)).ToList(), all.Where(f => !RequestFolders.MayRead(context, f)).ToList());
        }

        /// <summary>Says so when the hits are not from where the search was asked to look.</summary>
        public static string FoundIn(string place, string asked, ToolContext context) =>
            place.Equals(asked, PathUtil.Comparison) ? "" : $"(None in {Named(asked, context)}. These are in {Named(place, context)}:)\n";

        /// <summary>After hits in the opened folder: the other folders of the request that may have some as well.</summary>
        public static string AlsoThere(string place, OtherPlaces others, ToolContext context)
        {
            var rest = others.Searched.Concat(others.NotSearched).ToList();
            return rest.Count == 0 || others.Searched.Contains(place, PathUtil.Comparer)
                ? ""
                : $"\n(Only the opened folder was searched. {(rest.All(context.IsHandedOver) ? "The user also opened" : "The request also names")} {string.Join(", ", rest.Select(PathUtil.ToSlash))}: give that as path to search there.)";
        }

        static string Named(string place, ToolContext context) =>
            place.Equals(context.Root, PathUtil.Comparison) ? "the repository " + PathUtil.ToSlash(place) : context.Display(place);

        /// <summary>
        /// Where a search without a hit looked, and how to look elsewhere. A bare "no matches" reads as "it does not exist", also
        /// when the class is in the project next to the opened folder.
        /// </summary>
        public static string Searched(string place, int? files, ToolContext context, OtherPlaces? others = null)
        {
            var count = files is int n ? $"{n} files in " : "";
            if (File.Exists(place)) return $"Searched {context.Display(place)} only.";
            if (!context.IsInsideRoot(place)) return $"Searched {count}{context.Display(place)} only.";
            if (!place.Equals(context.Root, PathUtil.Comparison)) return $"Searched {count}{context.Display(place)} only; without path the whole repository is searched.";
            var too = others is { Searched: { Count: > 0 } also } ? " and in " + string.Join(", ", also.Select(PathUtil.ToSlash)) : "";
            var searched = $"Searched {count}the repository {PathUtil.ToSlash(context.Root)}{too} only, not other folders. ";
            if (others is { NotSearched: { Count: > 0 } ask }) return searched + $"The request also names {string.Join(", ", ask.Select(PathUtil.ToSlash))}: search again with path set to that.";
            return searched +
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

            var elsewhere = matches.Count > 0 ? new List<string>() : context.Others.List.Concat(RequestFolders.Referenced(context, CancellationToken.None)).Distinct(PathUtil.Comparer).ToList();
            foreach (var folder in elsewhere.Where(f => matches.Count == 0 && RequestFolders.MayRead(context, f)))
            {
                matches.AddRange(context.Walker.EnumerateFiles(folder).Take(50_000).Where(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)).Take(5).Select(context.Display));
            }

            return matches.Count == 0
                ? $" No file of the repository {PathUtil.ToSlash(context.Root)} has this name; one in another folder needs its full path." + TypeInOtherFile(name, context)
                : " Did you mean: " + string.Join(", ", matches) + "?";
        }

        /// <summary>
        /// Where the type is that a missing file is named after: "InvoiceRepository.cs" is looked for, and the class is in
        /// CoreRepositories.cs. "" when the name is no type's, or it takes too long to find out.
        /// </summary>
        public static string TypeInOtherFile(string fileName, ToolContext context)
        {
            var type = Path.GetFileNameWithoutExtension(fileName);
            if (!fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !SyntaxFacts.IsValidIdentifier(type)) return "";
            var declared = new Regex($@"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+{Regex.Escape(type)}\b", RegexOptions.CultureInvariant);
            var watch = Stopwatch.StartNew();
            foreach (var file in context.Walker.EnumerateFiles(context.Root).Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                if (watch.ElapsedMilliseconds > 2000) break;
                try
                {
                    var lines = File.ReadAllLines(file);
                    int at = Array.FindIndex(lines, l => declared.IsMatch(l) && !l.TrimStart().StartsWith("//", StringComparison.Ordinal));
                    if (at >= 0) return $" The type {type} is in {context.Display(file)}, line {at + 1}: read that file.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return "";
        }

        public static string FormatSize(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            _ => $"{bytes / (1024.0 * 1024):0.#} MB",
        };
    }
}
