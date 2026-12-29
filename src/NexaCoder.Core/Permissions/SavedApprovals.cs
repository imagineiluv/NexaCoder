using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Permissions
{
    /// <summary>How long an "Always" answer to a question holds.</summary>
    public enum RememberApproval
    {
        Session,

        /// <summary>Until the user deletes it: it is saved for the project (<see cref="SavedApprovals"/>).</summary>
        Project,

        /// <summary>The question comes each time, so "Always" is not offered.</summary>
        Never,
    }

    /// <summary>What an "Always" answer covers: an action or, for most actions, the one command, tool, site or path it was about.</summary>
    public sealed class Approval
    {
        // "--password x", "token=x", "Authorization: Bearer x", "https://me:x@host": not for a file that the user may show to others.
        static readonly Regex Secret = new(
            @"(password|passwd|pwd|token|secret|api[-_]?key|authorization|bearer)[""']?\s*[=:\s]\s*[""']?[^\s""']|://[^/\s:@]+:[^/\s@]+@",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Where work is done that a subagent could do: an answer that is kept here too, but allows nothing.</summary>
        internal const string WorkPlaceAction = "work_place";

        public Approval(string action, string resource, string place, bool isSaved = false, DateTime? savedUtc = null)
        {
            Action = action;
            Resource = resource;
            Place = place;
            IsSaved = isSaved;
            SavedUtc = savedUtc;
        }

        public string Action { get; }

        /// <summary>Empty when it covers every use of the action.</summary>
        public string Resource { get; }

        /// <summary>The folder a command runs in: relative to the project, empty for the project's own folder.</summary>
        public string Place { get; }

        /// <summary>False: it is forgotten when the session ends.</summary>
        public bool IsSaved { get; }

        /// <summary>Null when the file does not say it.</summary>
        public DateTime? SavedUtc { get; }

        /// <param name="root">The project, for <see cref="Place"/>; null keeps the request's scope as it is.</param>
        public static Approval For(PermissionRequest request, string? root)
        {
            var action = request.Action.ToLowerInvariant();
            return action is "edit" or "read" or PermissionEngine.McpStartAction
                ? new Approval(action, "", "")
                : new Approval(action, request.Resource.Trim(), PlaceOf(request.Scope, root));
        }

        public bool Covers(Approval other) =>
            Action == other.Action && Resource == other.Resource && Place.Equals(other.Place, PathUtil.Comparison);

        /// <summary>A command with a password or a key in it is remembered for the session, but not written to a file.</summary>
        public bool MayHoldSecret => Action is PermissionEngine.CommandAction or PermissionEngine.WebAction && Secret.IsMatch(Resource);

        /// <summary>"this command", for "Always ..." in a question.</summary>
        public static string Subject(PermissionRequest request) => request.Action.ToLowerInvariant() switch
        {
            PermissionEngine.CommandAction => "this command",
            PermissionEngine.McpAction => "this tool",
            PermissionEngine.WebAction => request.Resource == "search" ? "web searches" : "this site",
            PermissionEngine.ScreenAction => request.Resource == "windows" ? "the list of windows" : "the windows of this program",
            PermissionEngine.ScreenActAction => "working in this program",
            "external_directory" or PermissionEngine.ExternalReadAction => "this path",
            "build" => "this build",
            "test" => "these tests",
            "edit" => "all edits",
            var action => action,
        };

        /// <summary>What it allows, for a list: the command line, or "All edits".</summary>
        public string Text => Action == WorkPlaceAction ? (Resource == Agent.Subagents.WorkPlaces.Subagent ? "Work a subagent can do: always a subagent" : "Work a subagent can do: always this conversation")
            : Resource.Length > 0 ? Resource : Action == "edit" ? "All edits" : "All of " + Action;

        /// <summary>"command in src/App, saved 2026-12-29".</summary>
        public string Detail
        {
            get
            {
                var kind = Action switch
                {
                    PermissionEngine.McpAction => "MCP tool",
                    "external_directory" => "outside the project",
                    PermissionEngine.ExternalReadAction => "reading outside the project",
                    PermissionEngine.ScreenAction => "reading its windows",
                    PermissionEngine.ScreenActAction => "working in its windows",
                    WorkPlaceAction => "where it is done",
                    _ => Action,
                };
                return kind + (Place.Length > 0 ? " in " + Place : "") +
                       (!IsSaved ? ", this session only" : SavedUtc is { } saved ? ", saved " + saved.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : ", saved");
            }
        }

        static string PlaceOf(string? scope, string? root)
        {
            if (string.IsNullOrEmpty(scope)) return "";
            if (root is null || !Path.IsPathRooted(scope)) return scope!;
            var folder = PathUtil.Normalize(scope!);
            if (folder.Equals(root, PathUtil.Comparison)) return "";
            return PathUtil.IsBelow(root, folder) ? PathUtil.Below(root, folder) : PathUtil.ToSlash(folder);
        }
    }

    /// <summary>
    /// The "Always" answers of one project, in a file of the user's profile. It is not in the project, as whoever hands out a
    /// project could then allow commands on the PC of everybody who opens it. The file holds every project, by its folder, and
    /// is read again when it changed: another window may have written it, or the user.
    /// </summary>
    public sealed class SavedApprovals
    {
        static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        readonly object _gate = new();
        readonly string _root;
        List<Approval> _entries = new();
        (DateTime Written, long Length) _read = (DateTime.MinValue, -1);

        public SavedApprovals(string root, string filePath)
        {
            _root = PathUtil.Normalize(root);
            FilePath = filePath;
        }

        public static string DefaultPath => Path.Combine(Path.GetDirectoryName(NexaConfig.UserConfigPath) ?? ".", "approvals.json");

        public string Root => _root;

        public string FilePath { get; }

        /// <summary>Why the file could not be read or written; null when all is well.</summary>
        public string? Problem { get; private set; }

        /// <summary>The oldest first.</summary>
        public IReadOnlyList<Approval> All
        {
            get
            {
                lock (_gate)
                {
                    Refresh();
                    return _entries.ToArray();
                }
            }
        }

        public bool Contains(Approval approval) => All.Any(approval.Covers);

        /// <summary>False when it could not be saved.</summary>
        public bool Add(Approval approval) => Change(list =>
        {
            if (list.Any(node => Read(node) is { } saved && saved.Covers(approval))) return;
            var entry = new JsonObject { ["action"] = approval.Action };
            if (approval.Resource.Length > 0) entry["resource"] = approval.Resource;
            if (approval.Place.Length > 0) entry["folder"] = approval.Place;
            entry["saved"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            list.Add(entry);
        });

        public bool Remove(Approval approval) => Change(list =>
        {
            foreach (var node in list.Where(node => Read(node) is { } saved && saved.Covers(approval)).ToList()) list.Remove(node);
        });

        void Refresh()
        {
            var file = new FileInfo(FilePath);
            var now = file.Exists ? (file.LastWriteTimeUtc, file.Length) : (DateTime.MinValue, 0L);
            if (now == _read) return;
            try
            {
                _entries = List(Load()).Select(Read).OfType<Approval>().ToList();
                _read = now;
                Problem = null;
            }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                // Nothing is allowed by a file that cannot be read. It is tried again: another program may just be writing it.
                _entries = new List<Approval>();
                Problem = $"{FilePath} could not be read: {ex.Message}";
            }
        }

        /// <summary>Reads the file anew, changes this project's part and writes it, while no other NexaCoder does.</summary>
        bool Change(Action<JsonArray> change)
        {
            lock (_gate)
            {
                using var others = new Mutex(false, "NexaCoder.SavedApprovals");
                bool owned = false;
                try
                {
                    try
                    {
                        owned = others.WaitOne(TimeSpan.FromSeconds(3));
                    }
                    catch (AbandonedMutexException)
                    {
                        owned = true;
                    }

                    if (!owned) throw new IOException("another NexaCoder is writing it");
                    var file = Load();
                    var list = List(file);
                    change(list);
                    foreach (var name in Names(file)) file.Remove(name);
                    if (list.Count > 0) file[PathUtil.ToSlash(_root)] = list;
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    var temp = FilePath + ".tmp";
                    File.WriteAllText(temp, file.ToJsonString(Readable), new UTF8Encoding(false));
                    SessionStore.ReplaceFile(temp, FilePath);
                    _read = (DateTime.MinValue, -1);
                    Refresh();
                    return Problem is null;
                }
                catch (Exception ex) when (IsFileProblem(ex))
                {
                    // A file with a mistake in it is not replaced: the user can still mend it.
                    Problem = $"{FilePath} could not be changed: {ex.Message}";
                    return false;
                }
                finally
                {
                    if (owned) others.ReleaseMutex();
                }
            }
        }

        JsonObject Load()
        {
            if (!File.Exists(FilePath)) return new JsonObject();
            var text = File.ReadAllText(FilePath);
            if (text.Trim().Length == 0) return new JsonObject();
            return JsonNode.Parse(text, documentOptions: Lenient) as JsonObject ?? throw new JsonException("it is not a JSON object");
        }

        List<string> Names(JsonObject file) =>
            file.Select(p => p.Key).Where(name => PathUtil.ToSlash(name).TrimEnd('/').Equals(PathUtil.ToSlash(_root).TrimEnd('/'), PathUtil.Comparison)).ToList();

        /// <summary>This project's entries, taken out of the file's object.</summary>
        JsonArray List(JsonObject file)
        {
            var list = new JsonArray();
            foreach (var name in Names(file))
            {
                if (file[name] is not JsonArray entries) continue;
                foreach (var entry in entries.ToList())
                {
                    entries.Remove(entry);
                    list.Add(entry);
                }
            }

            return list;
        }

        /// <summary>Null for an entry that is not one, such as an action that does not exist.</summary>
        static Approval? Read(JsonNode? node)
        {
            if (node is not JsonObject entry) return null;
            if ((Text("action") == Approval.WorkPlaceAction ? Approval.WorkPlaceAction : PermissionEngine.NormalizeAction(Text("action"))) is not { } action) return null;
            bool whole = action is "edit" or "read";
            var resource = Text("resource") ?? "";
            if (!whole && resource.Length == 0) return null;
            var saved = DateTime.TryParse(Text("saved"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : (DateTime?)null;
            return new Approval(action, whole ? "" : resource, whole ? "" : Text("folder") ?? "", isSaved: true, saved);

            string? Text(string name) => entry[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        }

        static bool IsFileProblem(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException;
    }
}
