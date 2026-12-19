using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools
{
    /// <summary>todo_write: the model writes its plan for the request and ticks items off as it goes.</summary>
    public sealed class TodoWriteTool : ITool
    {
        readonly AgentSession _session;

        public TodoWriteTool(AgentSession session) => _session = session;

        public string Name => "todo_write";

        public string Description =>
            "Write your plan for the current request as a todo list, and send the whole list again whenever an item starts or is " +
            "done. Use it for any task with three or more steps: it keeps you on track, and the list is shown back to you after " +
            "each tool result. Keep exactly one item in_progress while you work on it; mark it completed as soon as it is done.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("todos", new JsonObject
            {
                ["type"] = "array",
                ["description"] = "The whole list, in order.",
                ["items"] = Schema.Object(
                    ("content", Schema.String("What to do, in a few words."), true),
                    ("status", Schema.Enum("Where the item stands.", TodoList.Pending, TodoList.InProgress, TodoList.Completed), true)),
            }, true));

        public string Summarize(ToolArgs args)
        {
            var items = Parse(args);
            return items is null ? "todo_write" : $"todo_write {items.Count(i => TodoList.Normalize(i.Status) == TodoList.Completed)}/{items.Count} done";
        }

        public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var items = Parse(args);
            if (items is null || items.Count == 0) return Task.FromResult(ToolResult.Error("todos must be a list of {\"content\": \"...\", \"status\": \"pending|in_progress|completed\"}."));
            _session.Todos.Set(items, _session.Turns);
            var open = _session.Todos.HasOpen ? "" : " All done: give your final answer.";
            return Task.FromResult(ToolResult.Ok($"Todo list ({_session.Todos.Progress}):\n{_session.Todos.Render()}{(open.Length > 0 ? "\n" + open.Trim() : "")}"));
        }

        /// <summary>The items, also from a list sent as a JSON string or as plain strings, as small models do. Null when unusable.</summary>
        static List<(string Content, string Status)>? Parse(ToolArgs args)
        {
            var node = args.Raw["todos"];
            if (node is JsonValue v && v.TryGetValue<string>(out var text))
            {
                try
                {
                    node = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            if (node is not JsonArray array) return null;
            var items = new List<(string, string)>();
            foreach (var item in array)
            {
                if (item is JsonObject o)
                {
                    var content = Text(o["content"]) ?? Text(o["task"]) ?? Text(o["title"]) ?? "";
                    items.Add((content, Text(o["status"]) ?? TodoList.Pending));
                }
                else if (Text(item) is { } plain)
                {
                    items.Add((plain, TodoList.Pending));
                }
            }

            return items;

            static string? Text(JsonNode? n) => n is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
        }
    }

    /// <summary>wiki_search: finds pages of the project wiki by words.</summary>
    public sealed class WikiSearchTool : ITool
    {
        readonly ProjectWiki _wiki;

        public WikiSearchTool(ProjectWiki wiki) => _wiki = wiki;

        public string Name => "wiki_search";

        public string Description =>
            "Search the project wiki (notes the team wrote about how this code works) for pages about a topic, class, message or " +
            "error. Returns page names with the lines that matched; read one with wiki_read.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("query", Schema.String("Words to look for; all of them should appear in a good page."), true),
            ("max_results", Schema.Integer("How many pages (default 8)."), false));

        public string Summarize(ToolArgs args) => "wiki_search " + (args.GetString("query") ?? "");

        public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Ok(_wiki.Search(args.RequireString("query"), System.Math.Max(1, System.Math.Min(20, args.GetInt("max_results") ?? 8)))));
    }

    /// <summary>wiki_read: reads a page of the project wiki by its [[name]].</summary>
    public sealed class WikiReadTool : ITool
    {
        readonly ProjectWiki _wiki;

        public WikiReadTool(ProjectWiki wiki) => _wiki = wiki;

        public string Name => "wiki_read";

        public string Description =>
            "Read a page of the project wiki by name: \"index\", \"[[page]]\" as pages link to each other, or its path. Shows the " +
            "pages that link to it too. Long pages come in parts: call again with offset.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("page", Schema.String("The page name, e.g. index or a [[link]] from another page."), true),
            ("offset", Schema.Integer("Character to start from, for the rest of a long page (default 0)."), false));

        public string Summarize(ToolArgs args) => "wiki_read " + (args.GetString("page") ?? "") + (args.GetInt("offset") is int o && o > 0 ? $" from {o}" : "");

        public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var text = _wiki.Read(args.RequireString("page"), args.GetInt("offset") ?? 0, context.Limits.ReadMaxBytes, out var error);
            return Task.FromResult(text is null ? ToolResult.Error(error) : ToolResult.Ok(text));
        }
    }
}
