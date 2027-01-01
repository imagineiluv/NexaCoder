using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Goals
{
    /// <summary>One deterministic, bounded observation. No file contents or model-authored success text are returned.</summary>
    public sealed record RecipeStepResult(string Id, string Kind, string Status, int Attempts,
        string? Path = null, string? Sha256 = null, bool ExactArtifact = false, int? RowCount = null, string? Reason = null,
        string? InputFingerprint = null, int? VerificationVersion = null);

    /// <summary>Evidence of exactly the declared assertions, never proof that they cover a natural-language task.</summary>
    public sealed record RecipeRunResult(string RecipePath, string? RecipeSha256, bool Passed, bool CannotRun,
        IReadOnlyList<RecipeStepResult> Steps, string? Error = null)
    {
        public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    /// <summary>
    /// Version-one executable recipe checks. Only typed local predicates; no shell, user code, MCP, writes,
    /// network, interpolation, or model calls. Preflight the whole recipe before reading any result artifact.
    /// </summary>
    public static class ExecutableRecipe
    {
        const int MaxRecipeBytes = 64 * 1024;
        const int MaxArtifactBytes = 2_000_000;
        const int MaxTotalBytes = 8_000_000;
        const int MaxSteps = 24;
        const int MaxRows = 10000;
        const int MaxColumns = 128;
        const int MaxExpectedRows = 512;
        const int MaxCellChars = 8192;
        static readonly Regex IdForm = new(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);
        static readonly Regex HashForm = new(@"\A[A-Fa-f0-9]{64}\z", RegexOptions.CultureInvariant);
        static readonly Regex DeviceName = new(@"\A(?:con|prn|aux|nul|clock\$|conin\$|conout\$|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|\z)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        internal static bool IsDigest(string s) => HashForm.IsMatch(s);

        enum Kind { Sha256, Csv, Json, BuildReceipt, TestReceipt }

        sealed record Row(int Number, string[] Values);
        sealed record CsvShape(string[] Header, int RowCount, Row[] Rows, HashSet<(int Row, int Column)>? Unknown);
        sealed record JsonShape(JsonElement? Exact, string[]? Keys, KeyValuePair<string[], JsonElement>[] Values);
        sealed record Step(string Id, string Name, Kind Kind, string? Path, bool Continue, int Retry,
            string? Digest = null, CsvShape? Csv = null, JsonShape? Json = null);

        sealed class Snapshot : IDisposable
        {
            public Snapshot(string path, FileStream stream, byte[] bytes)
            {
                Path = path;
                Stream = stream;
                Bytes = bytes;
                using var sha = SHA256.Create();
                Digest = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            }
            public string Path { get; }
            public FileStream Stream { get; }
            public byte[] Bytes { get; }
            public string Digest { get; }
            public void Dispose() => Stream.Dispose();
        }

        sealed class BlockedException : Exception
        {
            public BlockedException(string message) : base(message) { }
        }

        /// <summary>Check a local recipe. A goal must pass a pre-agreed digest; direct CLI selection may omit it.</summary>
        public static async Task<RecipeRunResult> RunAsync(string recipePath, ToolContext context, CancellationToken cancellationToken,
            string? expectedRecipeSha256 = null)
        {
            string? recipeDigest = null;
            var results = new List<RecipeStepResult>();
            var loaded = new Dictionary<string, Snapshot>(PathUtil.Comparer);
            long total = 0;
            try
            {
                ValidatePath(recipePath);
                if (Compat.IsWindows)
                {
                    var volume = Path.GetPathRoot(context.Root);
                    if (string.IsNullOrEmpty(volume) || volume.StartsWith("\\", StringComparison.Ordinal) ||
                        new DriveInfo(volume).DriveType == DriveType.Network)
                        throw new BlockedException("Recipe workspace must be on a local drive.");
                }
                if (expectedRecipeSha256 != null && !IsDigest(expectedRecipeSha256)) throw new BlockedException("Expected recipe digest must be SHA-256.");
                var recipe = await ReadAsync(recipePath, MaxRecipeBytes, context, cancellationToken).ConfigureAwait(false);
                loaded.Add(recipe.Path, recipe);
                total += recipe.Bytes.Length;
                recipeDigest = recipe.Digest;
                if (expectedRecipeSha256 != null && !recipeDigest.Equals(expectedRecipeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new BlockedException("Recipe digest does not match the explicit pinned digest.");

                using var document = ParseJson(recipe.Bytes);
                var steps = ParseSteps(document.RootElement);
                // Resolve every literal path and reject all unsafe/out-of-workspace input before reading results.
                foreach (var step in steps.Where(s => s.Path != null))
                {
                    string full = Resolve(step.Path!, context);
                    if (PathUtil.Comparer.Equals(full, recipe.Path)) throw new BlockedException("A recipe cannot check itself as an artifact.");
                }

                bool stopped = false;
                foreach (var step in steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = stopped
                        ? new RecipeStepResult(step.Id, step.Name, "skipped", 0, step.Path, Reason: "Stopped by previous required step.")
                        : await ExecuteAsync(step, context, cancellationToken).ConfigureAwait(false);
                    results.Add(result);
                    if (result.Status != "passed" && !step.Continue) stopped = true;
                }
                // Handles were opened read-only with no write/delete share. On Windows, later steps
                // cannot see a different version of the same artifact while the recipe is running.
                if (loaded.Values.Any(s => !PathUtil.IsUnder(context.Root, s.Path)))
                    return new RecipeRunResult(recipePath, recipeDigest, false, true, results, "Artifact path became unsafe during verification.");
                return new RecipeRunResult(recipePath, recipeDigest, results.All(r => r.Status == "passed"),
                    results.Any(r => r.Status == "blocked"), results);
            }
            catch (BlockedException ex)
            {
                return new RecipeRunResult(recipePath, recipeDigest, false, true, results, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or JsonException or NotSupportedException)
            {
                return new RecipeRunResult(recipePath, recipeDigest, false, true, results, "Recipe is unreadable, malformed or outside its limits.");
            }
            finally
            {
                foreach (var snapshot in loaded.Values) snapshot.Dispose();
            }

            async Task<RecipeStepResult> ExecuteAsync(Step step, ToolContext ctx, CancellationToken ct)
            {
                if (step.Kind is Kind.BuildReceipt or Kind.TestReceipt)
                {
                    var receipt = ctx.Verification.CurrentRecipeReceipt(step.Kind == Kind.TestReceipt, ctx.Root, ctx.Backups);
                    return receipt is { } value
                        ? new RecipeStepResult(step.Id, step.Name, "passed", 1, InputFingerprint: value.Fingerprint, VerificationVersion: value.Version)
                        : new RecipeStepResult(step.Id, step.Name, "failed", 1, Reason: "No current structured default-target receipt in this session; run the appropriate check first.");
                }
                string full;
                try { full = Resolve(step.Path!, ctx); }
                catch (BlockedException ex) { return new RecipeStepResult(step.Id, step.Name, "blocked", 0, step.Path, Reason: ex.Message); }
                for (int attempt = 1; ; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    Snapshot? artifact = null;
                    try
                    {
                        if (!loaded.TryGetValue(full, out artifact))
                        {
                            long limit = Math.Min(MaxArtifactBytes, Math.Min(ctx.Limits.MaxFileBytes, MaxTotalBytes - total));
                            if (limit <= 0) throw new BlockedException("Artifact byte budget exhausted.");
                            artifact = await ReadAsync(step.Path!, (int)limit, ctx, ct).ConfigureAwait(false);
                            loaded.Add(full, artifact);
                            total += artifact.Bytes.Length;
                        }

                        bool exact = false;
                        int? count = null;
                        string? error = null;
                        switch (step.Kind)
                        {
                            case Kind.Sha256:
                                exact = artifact.Digest.Equals(step.Digest, StringComparison.OrdinalIgnoreCase);
                                if (!exact) error = "Artifact digest differs.";
                                break;
                            case Kind.Csv:
                                error = CheckCsv(artifact.Bytes, step.Csv!, ct, out exact, out count);
                                break;
                            case Kind.Json:
                                error = CheckJson(artifact.Bytes, step.Json!, ct, out exact);
                                break;
                        }
                        return new RecipeStepResult(step.Id, step.Name, error is null ? "passed" : "failed", attempt,
                            step.Path, artifact.Digest, exact && error is null, count, error);
                    }
                    catch (BlockedException ex)
                    {
                        return new RecipeStepResult(step.Id, step.Name, "blocked", attempt, step.Path, Reason: ex.Message);
                    }
                    catch (FileNotFoundException)
                    {
                        return new RecipeStepResult(step.Id, step.Name, "failed", attempt, step.Path, Reason: "Artifact does not exist.");
                    }
                    catch (DirectoryNotFoundException)
                    {
                        return new RecipeStepResult(step.Id, step.Name, "failed", attempt, step.Path, Reason: "Artifact does not exist.");
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return new RecipeStepResult(step.Id, step.Name, "blocked", attempt, step.Path, Reason: "Artifact cannot be accessed.");
                    }
                    catch (IOException)
                    {
                        if (attempt <= step.Retry)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), ct).ConfigureAwait(false);
                            continue;
                        }
                        return new RecipeStepResult(step.Id, step.Name, "blocked", attempt, step.Path, Reason: "Artifact could not be read within retry limit.");
                    }
                    catch (Exception ex) when (ex is JsonException or FormatException or DecoderFallbackException or ArgumentException or InvalidDataException)
                    {
                        return new RecipeStepResult(step.Id, step.Name, "failed", attempt, step.Path, artifact?.Digest, Reason: "Artifact is malformed or outside its typed limits.");
                    }
                }
            }
        }

        static void ValidatePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.Length > 240 || path.Any(c => char.IsControl(c) || c is ':' or '*' or '?' or '"' or '\'' or '`') ||
                Path.IsPathRooted(path) || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) || path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("\\", StringComparison.Ordinal) ||
                path.Split('/', '\\').Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith(" ", StringComparison.Ordinal) ||
                    p.EndsWith(".", StringComparison.Ordinal) || DeviceName.IsMatch(p) ||
                    p.Equals(".git", StringComparison.OrdinalIgnoreCase) || p.Equals(".nexacoder", StringComparison.OrdinalIgnoreCase)))
                throw new BlockedException("Recipe paths must be literal relative workspace files.");
        }

        static string Resolve(string relative, ToolContext context)
        {
            ValidatePath(relative);
            string full = context.ResolvePath(relative);
            if (PathUtil.Comparer.Equals(full, context.Root) || !PathUtil.IsUnder(context.Root, full))
                throw new BlockedException("Recipe path is outside the workspace or unsafe.");
            return full;
        }

        static async Task<Snapshot> ReadAsync(string relative, int limit, ToolContext context, CancellationToken ct)
        {
            string full = Resolve(relative, context);
            if (await context.AuthorizeAsync("read", full, "Read recipe evidence: " + context.Display(full), null, ct).ConfigureAwait(false) != null)
                throw new BlockedException("Read permission was not granted.");
            if (!PathUtil.IsUnder(context.Root, full)) throw new BlockedException("Path changed or became unsafe.");
            ct.ThrowIfCancellationRequested();
            var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            try
            {
                long length = stream.Length;
                if (length < 0 || length > limit || length > context.Limits.MaxFileBytes)
                    throw new BlockedException("Recipe or artifact exceeds the byte limit.");
                var bytes = new byte[(int)length];
                for (int offset = 0; offset < bytes.Length;)
                {
                    int read = await stream.ReadAsync(bytes, offset, bytes.Length - offset, ct).ConfigureAwait(false);
                    if (read == 0) throw new IOException("File ended early.");
                    offset += read;
                }
                if (stream.ReadByte() != -1 || !PathUtil.IsUnder(context.Root, full))
                    throw new BlockedException("Artifact changed during read.");
                return new Snapshot(full, stream, bytes);
            }
            catch { stream.Dispose(); throw; }
        }

        static string Decode(byte[] bytes)
        {
            // Preserve CR/LF within quoted fields. Never guess an ANSI code page for a verification file.
            if (bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe)
                return new UnicodeEncoding(false, true, true).GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff)
                return new UnicodeEncoding(true, true, true).GetString(bytes, 2, bytes.Length - 2);
            int bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            return new UTF8Encoding(false, true).GetString(bytes, bom, bytes.Length - bom);
        }

        static JsonDocument ParseJson(byte[] bytes)
        {
            var document = JsonDocument.Parse(Decode(bytes), new JsonDocumentOptions { MaxDepth = 32 });
            try { CheckUnique(document.RootElement); return document; }
            catch { document.Dispose(); throw; }
        }

        static void CheckUnique(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var child in value.EnumerateObject())
                {
                    if (!seen.Add(child.Name)) throw new JsonException("Duplicate JSON property.");
                    CheckUnique(child.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var child in value.EnumerateArray()) CheckUnique(child);
        }

        static Step[] ParseSteps(JsonElement recipe)
        {
            Fields(recipe, "version", "steps");
            if (Number(recipe, "version", 1, 1) != 1) throw new FormatException("Unsupported recipe version.");
            var elements = Required(recipe, "steps", JsonValueKind.Array);
            if (elements.GetArrayLength() is < 1 or > MaxSteps) throw new FormatException("Recipe step count outside bounds.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            return elements.EnumerateArray().Select(e =>
            {
                string id = String(e, "id", 64);
                if (!IdForm.IsMatch(id) || !ids.Add(id)) throw new FormatException("Invalid or duplicate step ID.");
                string name = String(e, "kind", 32);
                Kind kind = name switch
                {
                    "sha256" => Kind.Sha256, "csv" => Kind.Csv, "json" => Kind.Json,
                    "build_receipt" => Kind.BuildReceipt, "test_receipt" => Kind.TestReceipt,
                    _ => throw new FormatException("Unsupported recipe step."),
                };
                string policy = e.TryGetProperty("onFailure", out _) ? String(e, "onFailure", 8) : "stop";
                if (policy is not ("stop" or "continue")) throw new FormatException("Unknown failure policy.");
                int retry = e.TryGetProperty("retry", out _) ? Number(e, "retry", 0, 2) : 0;
                if (kind is Kind.TestReceipt or Kind.BuildReceipt)
                {
                    Fields(e, "id", "kind", "onFailure");
                    return new Step(id, name, kind, null, policy == "continue", 0);
                }
                string path = String(e, "path", 240);
                ValidatePath(path);
                var step = new Step(id, name, kind, path, policy == "continue", retry);
                switch (kind)
                {
                    case Kind.Sha256:
                        Fields(e, "id", "kind", "onFailure", "retry", "path", "expectedSha256");
                        string digest = String(e, "expectedSha256", 64);
                        if (!IsDigest(digest)) throw new FormatException("Expected SHA-256 is malformed.");
                        return step with { Digest = digest };
                    case Kind.Csv:
                        Fields(e, "id", "kind", "onFailure", "retry", "path", "header", "rowCount", "rows", "unknownCells");
                        return step with { Csv = ParseCsvShape(e) };
                    default:
                        Fields(e, "id", "kind", "onFailure", "retry", "path", "expected", "keys", "values");
                        return step with { Json = ParseJsonShape(e) };
                }
            }).ToArray();
        }

        static CsvShape ParseCsvShape(JsonElement e)
        {
            string[] header = Strings(Required(e, "header", JsonValueKind.Array), MaxColumns);
            if (header.Length == 0 || header.Any(string.IsNullOrWhiteSpace) || header.Distinct(StringComparer.Ordinal).Count() != header.Length)
                throw new FormatException("Header must contain unique column names.");
            int rowCount = Number(e, "rowCount", 0, MaxRows);
            var rows = new List<Row>();
            var numbers = new HashSet<int>();
            if (e.TryGetProperty("rows", out var expected))
            {
                if (expected.ValueKind != JsonValueKind.Array || expected.GetArrayLength() > MaxExpectedRows) throw new FormatException("Invalid expected rows.");
                foreach (var row in expected.EnumerateArray())
                {
                    Fields(row, "row", "values");
                    int number = Number(row, "row", 1, rowCount);
                    var values = Strings(Required(row, "values", JsonValueKind.Array), header.Length);
                    if (values.Length != header.Length || !numbers.Add(number)) throw new FormatException("Wrong expected row width or repeated row.");
                    rows.Add(new Row(number, values));
                }
            }
            HashSet<(int Row, int Column)>? unknown = null;
            if (e.TryGetProperty("unknownCells", out var coordinates))
            {
                if (coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() > MaxExpectedRows * 2) throw new FormatException("Invalid UNKNOWN coordinates.");
                unknown = new HashSet<(int, int)>();
                foreach (var cell in coordinates.EnumerateArray())
                {
                    Fields(cell, "row", "column");
                    if (!unknown.Add((Number(cell, "row", 1, rowCount), Number(cell, "column", 1, header.Length))))
                        throw new FormatException("Repeated UNKNOWN coordinate.");
                }
                foreach (var row in rows)
                    for (int column = 0; column < row.Values.Length; column++)
                        if ((row.Values[column] == "UNKNOWN") != unknown.Contains((row.Number, column + 1)))
                            throw new FormatException("Expected rows and UNKNOWN coordinates disagree.");
            }
            return new CsvShape(header, rowCount, rows.ToArray(), unknown);
        }

        static JsonShape ParseJsonShape(JsonElement e)
        {
            if (e.TryGetProperty("expected", out var exact))
            {
                if (e.TryGetProperty("keys", out _) || e.TryGetProperty("values", out _)) throw new FormatException("Choose exact or partial JSON check.");
                return new JsonShape(exact, null, Array.Empty<KeyValuePair<string[], JsonElement>>());
            }
            string[] keys = Strings(Required(e, "keys", JsonValueKind.Array), MaxColumns);
            if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Length) throw new FormatException("Repeated key.");
            var values = Required(e, "values", JsonValueKind.Object).EnumerateObject().Take(MaxColumns + 1)
                .Select(p => new KeyValuePair<string[], JsonElement>(Pointer(p.Name), p.Value)).ToArray();
            if (values.Length > MaxColumns || values.Any(v => !keys.Contains(v.Key[0], StringComparer.Ordinal)))
                throw new FormatException("JSON pointer is outside allowed keys or count.");
            return new JsonShape(null, keys, values);
        }

        static string[] Pointer(string pointer)
        {
            if (!pointer.StartsWith("/", StringComparison.Ordinal) || pointer.Length > 512 || Regex.IsMatch(pointer, @"~(?![01])"))
                throw new FormatException("Invalid JSON pointer.");
            var parts = pointer.Substring(1).Split('/').Select(p => p.Replace("~1", "/").Replace("~0", "~")).ToArray();
            if (parts.Length > 32) throw new FormatException("JSON pointer too deep.");
            return parts;
        }

        static void Fields(JsonElement e, params string[] allowed)
        {
            if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal)))
                throw new FormatException("Unknown recipe field or non-object.");
        }
        static JsonElement Required(JsonElement e, string name, JsonValueKind kind) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == kind
                ? value : throw new FormatException("Missing or wrong recipe field.");
        static string String(JsonElement e, string name, int max) =>
            Required(e, name, JsonValueKind.String).GetString() is { } s && s.Length > 0 && s.Length <= max ? s : throw new FormatException("Recipe string outside bounds.");
        static int Number(JsonElement e, string name, int min, int max) =>
            Required(e, name, JsonValueKind.Number).TryGetInt32(out int n) && n >= min && n <= max ? n : throw new FormatException("Recipe number outside bounds.");
        static string[] Strings(JsonElement e, int max)
        {
            if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() > max) throw new FormatException("Recipe array outside bounds.");
            return e.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String && v.GetString() is { } s && s.Length <= MaxCellChars
                ? s : throw new FormatException("Recipe array string outside bounds.")).ToArray();
        }

        static string? CheckCsv(byte[] bytes, CsvShape shape, CancellationToken ct, out bool exact, out int? count)
        {
            exact = false;
            var rows = Csv(Decode(bytes), ct);
            count = Math.Max(0, rows.Count - 1);
            if (rows.Count == 0 || !rows[0].SequenceEqual(shape.Header, StringComparer.Ordinal)) return "CSV header differs.";
            if (count != shape.RowCount) return "CSV data row count differs.";
            var unknown = new HashSet<(int Row, int Column)>();
            for (int r = 1; r < rows.Count; r++)
            {
                ct.ThrowIfCancellationRequested();
                if (rows[r].Length != shape.Header.Length) return "CSV data row width differs at row " + r + ".";
                for (int c = 0; c < rows[r].Length; c++)
                    if (rows[r][c] == "UNKNOWN") unknown.Add((r, c + 1));
            }
            foreach (var row in shape.Rows)
                if (!row.Values.SequenceEqual(rows[row.Number], StringComparer.Ordinal)) return "CSV expected row differs at data row " + row.Number + ".";
            if (shape.Unknown != null && !unknown.SetEquals(shape.Unknown)) return "CSV UNKNOWN coordinates differ.";
            exact = shape.Rows.Length == shape.RowCount;
            return null;
        }

        // A strict CSV reader: quote only an entire field, allow doubled quotes and embedded CR/LF,
        // preserve empty cells and reject unterminated quotes/data after a closing quote.
        static List<string[]> Csv(string text, CancellationToken ct)
        {
            var rows = new List<string[]>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false, closed = false, endedRow = true;
            for (int i = 0; i < text.Length; i++)
            {
                if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                char ch = text[i];
                endedRow = false;
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                        else { quoted = false; closed = true; }
                    }
                    else cell.Append(ch);
                }
                else if (ch is ',' or '\r' or '\n')
                {
                    EndCell();
                    if (ch != ',')
                    {
                        if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                        EndRow();
                    }
                }
                else if (closed) throw new FormatException("CSV has text after a closing quote.");
                else if (ch == '"')
                {
                    if (cell.Length != 0) throw new FormatException("Unquoted CSV field contains a quote.");
                    quoted = true;
                }
                else cell.Append(ch);
                if (cell.Length > MaxCellChars) throw new FormatException("CSV cell exceeds limit.");
            }
            if (quoted) throw new FormatException("CSV quote not terminated.");
            if (!endedRow) { EndCell(); EndRow(); }
            return rows;

            void EndCell()
            {
                if (row.Count >= MaxColumns) throw new FormatException("CSV column count exceeds limit.");
                row.Add(cell.ToString());
                cell.Clear();
                closed = false;
            }
            void EndRow()
            {
                if (rows.Count >= MaxRows + 1) throw new FormatException("CSV row count exceeds limit.");
                rows.Add(row.ToArray());
                row.Clear();
                endedRow = true;
            }
        }

        static string? CheckJson(byte[] bytes, JsonShape shape, CancellationToken ct, out bool exact)
        {
            exact = false;
            using var doc = ParseJson(bytes);
            var root = doc.RootElement;
            if (shape.Exact is { } expected)
            {
                exact = Equal(root, expected, ct);
                return exact ? null : "JSON artifact differs from the exact expected structure.";
            }
            if (root.ValueKind != JsonValueKind.Object ||
                !new HashSet<string>(root.EnumerateObject().Select(p => p.Name), StringComparer.Ordinal).SetEquals(shape.Keys!))
                return "JSON allowed root keys differ.";
            foreach (var value in shape.Values)
            {
                ct.ThrowIfCancellationRequested();
                var actual = root;
                foreach (var part in value.Key)
                {
                    if (actual.ValueKind == JsonValueKind.Object && actual.TryGetProperty(part, out var item)) actual = item;
                    else if (actual.ValueKind == JsonValueKind.Array && int.TryParse(part, out int index) && index >= 0 &&
                        index.ToString(System.Globalization.CultureInfo.InvariantCulture) == part && index < actual.GetArrayLength()) actual = actual[index];
                    else return "JSON required pointer was not found.";
                }
                if (!Equal(actual, value.Value, ct)) return "JSON required pointer value differs.";
            }
            return null;
        }

        static bool Equal(JsonElement a, JsonElement b, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (a.ValueKind != b.ValueKind) return false;
            switch (a.ValueKind)
            {
                case JsonValueKind.Object:
                    var props = b.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
                    int count = 0;
                    foreach (var p in a.EnumerateObject())
                    {
                        count++;
                        if (!props.TryGetValue(p.Name, out var expected) || !Equal(p.Value, expected, ct)) return false;
                    }
                    return count == props.Count;
                case JsonValueKind.Array:
                    if (a.GetArrayLength() != b.GetArrayLength()) return false;
                    for (int i = 0; i < a.GetArrayLength(); i++) if (!Equal(a[i], b[i], ct)) return false;
                    return true;
                case JsonValueKind.String: return a.GetString() == b.GetString();
                case JsonValueKind.Number: return a.GetRawText() == b.GetRawText();
                default: return true;
            }
        }
    }
}
