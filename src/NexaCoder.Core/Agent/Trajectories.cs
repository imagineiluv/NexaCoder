using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>One request of a transcript with everything the model did for it, and how it ended.</summary>
    public sealed class Trajectory
    {
        public string Session { get; set; } = "";
        public int Turn { get; set; }
        public string Time { get; set; } = "";
        public string? Model { get; set; }
        public bool TextMode { get; set; }
        public string System { get; set; } = "";
        public JsonArray? Tools { get; set; }

        /// <summary>The answer was final: not cancelled, stuck, cut by a limit or ended by an error.</summary>
        public bool Completed { get; set; }

        /// <summary>What showed that the result is right: "build", "test", "goal" or "eval". Null: nothing did.</summary>
        public string? Check { get; set; }

        /// <summary>The evaluation task, when it was one.</summary>
        public string? Task { get; set; }

        /// <summary>The user took the changes back.</summary>
        public bool Undone { get; set; }

        /// <summary>The conversation was summarized while the model worked, so the messages are not what it saw.</summary>
        public bool Summarized { get; set; }

        public List<ChatMessage> Messages { get; } = new();

        /// <summary>The earlier requests of the conversation and their answers, without the work between them.</summary>
        public IReadOnlyList<ChatMessage> Before { get; set; } = Array.Empty<ChatMessage>();

        public string Request => Messages.FirstOrDefault(m => m.Role == Roles.User && m.Kind == MessageKind.Normal)?.Content ?? "";

        public bool Usable => Completed && !Undone && !Summarized && Request.Length > 0 && Messages.Any(m => m.Role == Roles.Assistant);

        public bool Passed => Usable && Check is not null;

        /// <summary>One line of training data: messages and tools as an OpenAI-compatible server gets them, and where it is from.</summary>
        public JsonObject ToJson()
        {
            var all = new List<ChatMessage> { ChatMessage.System(System) };
            all.AddRange(Before);
            all.AddRange(Messages);
            var o = new JsonObject { ["messages"] = OpenAiChatClient.SerializeMessages(all, TextMode, sendReasoning: true) };
            if (!TextMode && Tools is { Count: > 0 }) o["tools"] = Tools.DeepClone();
            var from = new JsonObject { ["session"] = Session, ["turn"] = Turn, ["time"] = Time, ["model"] = Model, ["check"] = Check };
            if (Task is not null) from["task"] = Task;
            o["nexacoder"] = from;
            return o;
        }
    }

    /// <summary>Reads the requests back out of the transcripts that <see cref="TranscriptLog"/> writes.</summary>
    public static class Trajectories
    {
        /// <summary>
        /// The finished requests of one transcript, oldest first. Transcripts from before requests were marked in them give none.
        /// Lines that cannot be read (a session that is running) are skipped.
        /// </summary>
        public static IReadOnlyList<Trajectory> Read(string path)
        {
            var result = new List<Trajectory>();
            var before = new List<ChatMessage>();
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            var notes = new List<ChatMessage>(); // written between two requests, sent with the next one
            JsonObject? prompt = null;
            Trajectory? open = null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                JsonObject o;
                try
                {
                    if (JsonNode.Parse(line) is not JsonObject parsed) continue;
                    o = parsed;
                }
                catch (JsonException)
                {
                    continue;
                }

                if (o["request"] is not null)
                {
                    open = new Trajectory { Session = Path.GetFileNameWithoutExtension(path), Turn = (int)o["request"]!, Time = (string?)o["time"] ?? "", Before = before.ToList() };
                    open.Messages.AddRange(notes);
                    notes.Clear();
                }
                else if (o["system"] is not null)
                {
                    prompt = o;
                }
                else if (o["outcome"] is not null && open is not null)
                {
                    open.Completed = (string?)o["outcome"] == nameof(AgentStopReason.Completed);
                    open.Check = (string?)o["check"];
                    open.Model = (string?)prompt?["model"];
                    open.TextMode = (bool?)prompt?["textMode"] ?? false;
                    open.System = (string?)prompt?["system"] ?? "";
                    open.Tools = prompt?["tools"] as JsonArray;

                    // A question NexaCoder took back again (the self-review) has no answer.
                    while (open.Messages.Count > 0 && open.Messages[open.Messages.Count - 1].Role == Roles.User) open.Messages.RemoveAt(open.Messages.Count - 1);
                    if (prompt is not null) result.Add(open);
                    if (open.Request.Length > 0)
                    {
                        before.Add(ChatMessage.User(open.Request));
                        before.Add(ChatMessage.Assistant(open.Messages.LastOrDefault(m => m.Role == Roles.Assistant && m.ToolCalls is null)?.Content ?? "(stopped)"));
                    }

                    open = null;
                }
                else if (o["verified"] is not null && result.Count > 0)
                {
                    result[result.Count - 1].Check = (string?)o["verified"];
                    result[result.Count - 1].Task = (string?)o["task"];
                }
                else if (o["undone"] is not null || o["redone"] is not null)
                {
                    int turn = (int)(o["undone"] ?? o["redone"])!;
                    foreach (var t in result.Where(t => t.Turn == turn)) t.Undone = o["undone"] is not null;
                }
                else if (o["role"] is not null)
                {
                    var message = MessageFrom(o, names);
                    if (message.Kind == MessageKind.Summary)
                    {
                        if (open is not null) open.Summarized = true;
                    }
                    else if (open is not null)
                    {
                        open.Messages.Add(message);
                    }
                    else
                    {
                        notes.Add(message);
                    }
                }
            }

            return result;
        }

        static ChatMessage MessageFrom(JsonObject o, Dictionary<string, string> names)
        {
            List<ToolCall>? calls = null;
            if (o["tool_calls"] is JsonArray array)
            {
                calls = array.OfType<JsonObject>().Select(c => new ToolCall((string?)c["id"] ?? "", (string?)c["name"] ?? "", (string?)c["arguments"] ?? "{}")).ToList();
                foreach (var c in calls) names[c.Id] = c.Name;
            }

            var id = (string?)o["tool_call_id"];
            return new ChatMessage
            {
                Role = (string?)o["role"] ?? Roles.User,
                Content = (string?)o["content"],
                RawContent = (string?)o["raw"],
                Reasoning = (string?)o["reasoning"],
                Kind = Enum.TryParse<MessageKind>((string?)o["kind"], ignoreCase: true, out var kind) ? kind : MessageKind.Normal,
                ToolCallId = id,
                ToolName = id is not null && names.TryGetValue(id, out var name) ? name : null,
                ToolCalls = calls is { Count: > 0 } ? calls : null,
                TextToolCalls = (bool?)o["text_tool_calls"] ?? false,
            };
        }
    }
}
