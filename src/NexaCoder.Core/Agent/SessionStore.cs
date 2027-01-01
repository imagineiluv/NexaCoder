using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>A saved session as listed by <see cref="SessionStore.List"/>.</summary>
    public sealed record SessionInfo(string Id, string Title, DateTimeOffset Created, DateTimeOffset Updated, int Messages, int Summaries, AgentMode Mode, string? Model);

    /// <summary>A session read back from disk, with its undo entries.</summary>
    public sealed record SavedSession(AgentSession Session, IReadOnlyList<FileChange> Undo, DateTimeOffset Updated, string? Model, int Repairs)
    {
        /// <summary>Calls with no durable receipt. They may have run, so they cannot be replayed based on history alone.</summary>
        public int UncertainToolCalls { get; init; }
    }

    /// <summary>
    /// Saves sessions to .nexacoder/sessions/&lt;id&gt;.json so they can be continued later (nexacoder -c). The file holds
    /// the conversation as the model sees it (after pruning and summaries) and is replaced after every step; the
    /// .jsonl transcript next to it keeps every message ever sent, for debugging. Pictures are files of their own in the folder
    /// images, named after what is in them, so the session file stays small.
    /// </summary>
    public sealed class SessionStore
    {
        const int FormatVersion = 1;
        internal const string UnknownReceipt = "ERROR: No durable receipt was saved; the outcome is unknown. This operation may already have run. Do not repeat it or assume it failed. Inspect the current state with read-only checks and ask the user to review before resuming changes.";

        static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        readonly string _root;
        readonly object _leaseGate = new();
        string? _leasedSession;

        public SessionStore(string root, string folder)
        {
            _root = root;
            Folder = folder;
        }

        /// <summary>The store in &lt;root&gt;/.nexacoder/sessions; <paramref name="create"/> false only reads (lists) it.</summary>
        public static SessionStore ForRepository(string root, bool create = true) =>
            new(root, Path.Combine(create ? StateDirectory.Ensure(root) : Path.Combine(root, StateDirectory.Name), "sessions"));

        public string Folder { get; }

        public string PathFor(string id) => Path.Combine(Folder, id + ".json");

        public string LogPathFor(string id) => Path.Combine(Folder, id + ".jsonl");

        string LockPathFor(string id) => PathFor(id) + ".persistent.lock";

        FileStream OpenWriteLease(string id)
        {
            string path = LockPathFor(id);
            if (!PathUtil.IsUnder(Folder, path)) throw new IOException("Unsafe session lease path.");
            Directory.CreateDirectory(Folder);
            if (!PathUtil.IsUnder(Folder, path)) throw new IOException("Unsafe session lease path.");
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        internal IDisposable AcquirePersistentLease(string id)
        {
            lock (_leaseGate)
            {
                if (_leasedSession is not null) throw new IOException("A persistent session already owns this store.");
                var stream = OpenWriteLease(id);
                _leasedSession = id;
                return new GoalLease(this, stream);
            }
        }

        sealed class GoalLease : IDisposable
        {
            readonly SessionStore _owner;
            FileStream? _stream;
            public GoalLease(SessionStore owner, FileStream stream) { _owner = owner; _stream = stream; }
            public void Dispose()
            {
                lock (_owner._leaseGate)
                {
                    if (_stream is null) return;
                    _stream.Dispose();
                    _stream = null;
                    _owner._leasedSession = null;
                }
            }
        }

        /// <summary>Only a session that works on a goal for longer than one run is guarded against a second program; the others need no file for it.</summary>
        FileStream? WriteLease(AgentSession session)
        {
            if (session.Goal?.PersistentBudget is null && !File.Exists(LockPathFor(session.Id))) return null;
            lock (_leaseGate)
                return string.Equals(_leasedSession, session.Id, StringComparison.Ordinal) ? null : OpenWriteLease(session.Id);
        }

        public void Save(AgentSession session, BackupStore? backups = null, string? model = null)
        {
            using var writeLease = WriteLease(session);
            var messages = new JsonArray();
            foreach (var m in session.History) messages.Add(ToJson(m));

            var undo = new JsonArray();
            if (backups is not null)
            {
                foreach (var c in backups.Changes)
                {
                    var entry = new JsonObject { ["turn"] = c.Turn, ["path"] = Store(c.Target), ["backup"] = c.Backup is null ? null : Store(c.Backup) };
                    if (c.AfterHash is not null) entry["afterHash"] = c.AfterHash;
                    undo.Add(entry);
                }
            }

            var o = new JsonObject
            {
                ["version"] = FormatVersion,
                ["id"] = session.Id,
                ["title"] = session.Title,
                ["created"] = session.Created.ToString("O", CultureInfo.InvariantCulture),
                ["updated"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
                ["mode"] = session.Mode.ToString().ToLowerInvariant(),
                ["recoveryPending"] = session.RecoveryPendingCount,
                ["model"] = model,
                ["currentRequest"] = session.CurrentRequest,
                ["summaries"] = session.Summaries,
                ["turns"] = session.Turns,
                ["promptTokens"] = session.TotalPromptTokens,
                ["completionTokens"] = session.TotalCompletionTokens,
                ["estimateScale"] = session.EstimateScale,
                ["todos"] = session.Todos.HasOpen
                    ? new JsonArray(session.Todos.Items.Select(i => (JsonNode)new JsonObject { ["content"] = i.Content, ["status"] = i.Status }).ToArray())
                    : null,
                ["todosTurn"] = session.Todos.Turn,
                ["goal"] = session.Goal?.ToJson(),
                ["folders"] = session.Folders.Added.Count == 0 ? null : new JsonArray(session.Folders.Added.Select(f => (JsonNode)PathUtil.ToSlash(f)!).ToArray()),
                ["messages"] = messages,
                ["undo"] = undo,
            };

            Directory.CreateDirectory(Folder);
            var path = PathFor(session.Id);
            // Both ordinary and persistent work need a durable receipt. Never replace a valid checkpoint via
            // a copy that could be interrupted, and never let two saves share a temporary file.
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            if (!PathUtil.IsUnder(Folder, path) || !PathUtil.IsUnder(Folder, temp)) throw new IOException("Unsafe session checkpoint path.");
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(o.ToJsonString(WriteOptions));
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (!PathUtil.IsUnder(Folder, path) || !PathUtil.IsUnder(Folder, temp)) throw new IOException("Unsafe session checkpoint path.");
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                try { if (PathUtil.IsUnder(Folder, temp) && File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        /// <summary>Reads a saved session. Throws FileNotFoundException or InvalidDataException.</summary>
        public SavedSession Load(string id)
        {
            var path = PathFor(id);
            if (!File.Exists(path)) throw new FileNotFoundException($"No saved session '{id}' in {Folder}.");
            try
            {
                var o = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidDataException("the root is not an object");
                var session = new AgentSession((string?)o["id"] ?? id)
                {
                    Title = (string?)o["title"],
                    Created = ParseTime((string?)o["created"]) ?? File.GetCreationTime(path),
                    Mode = Enum.TryParse<AgentMode>((string?)o["mode"], ignoreCase: true, out var mode) ? mode : AgentMode.Build,
                    CurrentRequest = (string?)o["currentRequest"],
                    Summaries = (int?)o["summaries"] ?? 0,
                    Turns = (int?)o["turns"] ?? 0,
                    EstimateScale = (double?)o["estimateScale"] ?? 1.0,
                    Goal = Goals.GoalState.FromJson(o["goal"]),
                };
                session.RestoreTotals((long?)o["promptTokens"] ?? 0, (long?)o["completionTokens"] ?? 0);
                if (o["todos"] is JsonArray todos)
                {
                    session.Todos.Set(todos.OfType<JsonObject>().Select(t => ((string?)t["content"] ?? "", (string?)t["status"] ?? "")), (int?)o["todosTurn"] ?? 0);
                }

                if (o["folders"] is JsonArray folders)
                {
                    foreach (var folder in folders.Select(f => (string?)f).Where(f => f is { Length: > 0 } && Path.IsPathRooted(f))) session.Folders.Add(PathUtil.Normalize(folder!));
                }

                if (o["messages"] is JsonArray messages)
                {
                    foreach (var node in messages)
                    {
                        if (node is JsonObject m) session.History.Add(FromJson(m));
                    }
                }

                int repairs = Repair(session.History, out int missingReceipts);
                // A missing receipt never establishes that an operation did not run. Resume in inspection mode,
                // not in a mode that would allow the model to repeat a side effect under an old approval.
                session.RequireRecoveryReview(Math.Max(0, (int?)o["recoveryPending"] ?? 0));
                session.RequireRecoveryReview(missingReceipts);
                var undo = new List<FileChange>();
                if (o["undo"] is JsonArray entries)
                {
                    foreach (var node in entries)
                    {
                        if (node is not JsonObject e || (string?)e["path"] is not { Length: > 0 } target) continue;
                        undo.Add(new FileChange(
                            (int?)e["turn"] ?? 0, Resolve(target), (string?)e["backup"] is { Length: > 0 } backup ? Resolve(backup) : null, (string?)e["afterHash"]));
                    }
                }

                var updated = ParseTime((string?)o["updated"]) ?? File.GetLastWriteTime(path);
                return new SavedSession(session, undo, updated, (string?)o["model"], repairs) { UncertainToolCalls = session.RecoveryPendingCount };
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or InvalidCastException)
            {
                throw new InvalidDataException($"{path} is damaged: {ex.Message}", ex);
            }
        }

        /// <summary>Saved sessions, most recently used first. Damaged files are skipped.</summary>
        public IReadOnlyList<SessionInfo> List(int max = 20)
        {
            var result = new List<SessionInfo>();
            foreach (var file in SessionFiles().Take(Math.Max(1, max)))
            {
                var info = TryReadInfo(file);
                if (info is not null) result.Add(info);
            }

            return result;
        }

        /// <summary>The id of the most recently used session, or null when there is none.</summary>
        public string? Latest() => SessionFiles().Select(f => Path.GetFileNameWithoutExtension(f.Name)).FirstOrDefault();

        /// <summary>Finds a session by its id or a unique part of it (e.g. the last four characters).</summary>
        public string? Resolve(string idOrPart, out string? problem)
        {
            problem = null;
            var wanted = idOrPart.Trim();
            var ids = SessionFiles().Select(f => Path.GetFileNameWithoutExtension(f.Name)).ToList();
            var exact = ids.FirstOrDefault(id => id.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;

            var matches = wanted.Length == 0 ? new List<string>() : ids.Where(id => id.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (matches.Count == 1) return matches[0];
            problem = matches.Count == 0
                ? $"No saved session matches '{wanted}'. Run 'nexacoder sessions' to list them."
                : $"'{wanted}' matches several sessions: {string.Join(", ", matches.Take(5))}{(matches.Count > 5 ? ", ..." : "")}.";
            return null;
        }

        /// <summary>
        /// Makes a loaded history valid for the next request: every tool call gets a result (the program may have
        /// stopped while a tool ran), and results without a matching call are dropped. Returns the number of fixes.
        /// </summary>
        public static int Repair(List<ChatMessage> history) => Repair(history, out _);

        static int Repair(List<ChatMessage> history, out int missingReceipts)
        {
            int fixes = 0;
            missingReceipts = 0;
            var result = new List<ChatMessage>(history.Count);
            for (int i = 0; i < history.Count; i++)
            {
                var m = history[i];
                if (m.Role == Roles.Tool)
                {
                    fixes++;
                    continue;
                }

                result.Add(m);
                if (m.Role != Roles.Assistant || m.ToolCalls is not { Count: > 0 } calls) continue;

                var answered = new HashSet<string>(StringComparer.Ordinal);
                while (i + 1 < history.Count && history[i + 1].Role == Roles.Tool)
                {
                    var t = history[++i];
                    if (t.ToolCallId is not null && calls.Any(c => c.Id == t.ToolCallId) && answered.Add(t.ToolCallId)) result.Add(t);
                    else fixes++;
                }

                foreach (var call in calls)
                {
                    if (answered.Contains(call.Id)) continue;
                    result.Add(ChatMessage.Tool(call.Id, call.Name, UnknownReceipt));
                    missingReceipts++;
                    fixes++;
                }
            }

            history.Clear();
            history.AddRange(result);
            return fixes;
        }

        IEnumerable<FileInfo> SessionFiles()
        {
            if (!Directory.Exists(Folder)) return Enumerable.Empty<FileInfo>();
            return new DirectoryInfo(Folder).GetFiles("*.json")
                .Where(f => f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc);
        }

        static SessionInfo? TryReadInfo(FileInfo file)
        {
            try
            {
                using var stream = file.OpenRead();
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;
                string? Text(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                int Number(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;

                var id = Text("id") ?? Path.GetFileNameWithoutExtension(file.Name);
                int messages = root.TryGetProperty("messages", out var list) && list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
                var mode = Enum.TryParse<AgentMode>(Text("mode"), ignoreCase: true, out var m) ? m : AgentMode.Build;
                return new SessionInfo(
                    id,
                    Text("title") ?? "(no title)",
                    ParseTime(Text("created")) ?? file.CreationTime,
                    ParseTime(Text("updated")) ?? file.LastWriteTime,
                    messages,
                    Number("summaries"),
                    mode,
                    Text("model"));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }

        string ImageFolder => Path.Combine(Folder, "images");

        JsonObject ToJson(ChatImage image)
        {
            string name;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                name = BitConverter.ToString(sha.ComputeHash(image.Data), 0, 12).Replace("-", "").ToLowerInvariant() + (image.MediaType == "image/jpeg" ? ".jpg" : ".png");
            }

            var file = Path.Combine(ImageFolder, name);
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(ImageFolder);
                File.WriteAllBytes(file + ".tmp", image.Data);
                ReplaceFile(file + ".tmp", file);
            }

            return new JsonObject { ["path"] = image.Path, ["file"] = name, ["width"] = image.Width, ["height"] = image.Height };
        }

        /// <summary>The pictures of a saved message; one whose file is gone is left out, and the message says so.</summary>
        List<ChatImage>? ImagesFrom(JsonArray? saved, ref string? content)
        {
            if (saved is null) return null;
            var images = new List<ChatImage>();
            foreach (var o in saved.OfType<JsonObject>())
            {
                var path = (string?)o["path"] ?? "";
                var name = Path.GetFileName((string?)o["file"] ?? "");
                try
                {
                    var data = File.ReadAllBytes(Path.Combine(ImageFolder, name));
                    images.Add(new ChatImage(path, name.EndsWith(".jpg", StringComparison.Ordinal) ? "image/jpeg" : "image/png", (int?)o["width"] ?? 0, (int?)o["height"] ?? 0, data));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    content += $"\n[the picture {path} is no longer there]";
                }
            }

            return images.Count > 0 ? images : null;
        }

        JsonObject ToJson(ChatMessage m)
        {
            var o = new JsonObject { ["role"] = m.Role, ["content"] = m.Images?.Any(i => !i.Kept) == true ? WindowPictures.Gone : m.Content };
            if (m.Images?.Where(i => i.Kept).ToList() is { Count: > 0 } images) o["images"] = new JsonArray(images.Select(i => (JsonNode)ToJson(i)).ToArray());
            if (m.Kind != MessageKind.Normal) o["kind"] = m.Kind.ToString().ToLowerInvariant();
            if (m.Turn != 0) o["turn"] = m.Turn;
            if (m.RawContent is not null) o["raw"] = m.RawContent;
            if (m.Reasoning is not null) o["reasoning"] = m.Reasoning;
            if (m.ToolCallId is not null) o["toolCallId"] = m.ToolCallId;
            if (m.ToolName is not null) o["toolName"] = m.ToolName;
            if (m.Pruned) o["pruned"] = true;
            if (m.ToolCalls is { Count: > 0 })
            {
                var calls = new JsonArray();
                foreach (var c in m.ToolCalls)
                {
                    var call = new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["arguments"] = c.Arguments };
                    if (c.Extra is not null) call["extra"] = c.Extra.DeepClone();
                    calls.Add(call);
                }

                o["toolCalls"] = calls;
                if (m.TextToolCalls) o["textToolCalls"] = true;
            }

            return o;
        }

        ChatMessage FromJson(JsonObject o)
        {
            var content = (string?)o["content"];
            var images = ImagesFrom(o["images"] as JsonArray, ref content);
            List<ToolCall>? calls = null;
            if (o["toolCalls"] is JsonArray array)
            {
                calls = new List<ToolCall>();
                foreach (var node in array)
                {
                    if (node is not JsonObject c) continue;
                    var extra = c["extra"] is JsonObject e ? (JsonObject)e.DeepClone() : null;
                    calls.Add(new ToolCall((string?)c["id"] ?? ToolCallIds.New(), (string?)c["name"] ?? "", (string?)c["arguments"] ?? "{}", extra));
                }
            }

            return new ChatMessage
            {
                Role = (string?)o["role"] ?? Roles.User,
                Content = content,
                Images = images,
                Kind = Enum.TryParse<MessageKind>((string?)o["kind"], ignoreCase: true, out var kind) ? kind : MessageKind.Normal,
                RawContent = (string?)o["raw"],
                Reasoning = (string?)o["reasoning"],
                ToolCallId = (string?)o["toolCallId"],
                ToolName = (string?)o["toolName"],
                Pruned = (bool?)o["pruned"] ?? false,
                ToolCalls = calls is { Count: > 0 } ? calls : null,
                TextToolCalls = (bool?)o["textToolCalls"] ?? false,
                Turn = (int?)o["turn"] ?? 0,
            };
        }

        /// <summary>Paths inside the repository are stored relative to it, so a moved repository keeps working.</summary>
        string Store(string fullPath) => PathUtil.IsUnder(_root, fullPath) ? PathUtil.Relative(_root, fullPath) : fullPath;

        string Resolve(string stored) => Path.IsPathRooted(stored) ? stored : PathUtil.Normalize(Path.Combine(_root, stored));

        static DateTimeOffset? ParseTime(string? text) =>
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? time : null;

        internal static void ReplaceFile(string temp, string path)
        {
            if (!File.Exists(path))
            {
                File.Move(temp, path);
                return;
            }

            try
            {
                File.Replace(temp, path, null);
            }
            catch (IOException)
            {
                // Some file systems (network shares) or a virus scanner holding the file: fall back to a plain copy.
                File.Copy(temp, path, overwrite: true);
                File.Delete(temp);
            }
        }
    }
}
