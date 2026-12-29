using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools
{
    /// <summary>
    /// remember: the model saves a fact about the repository in .nexacoder/memory.md, which later sessions read. It writes
    /// only NexaCoder's own folder, so it needs no approval and works in plan mode too. Offered when agent.memory is on.
    /// </summary>
    public sealed class RememberTool : ITool
    {
        readonly ProjectMemory _memory;

        public RememberTool(ProjectMemory memory) => _memory = memory;

        public string Name => "remember";

        public string Description =>
            "Save a fact about this repository for later sessions, which start without this conversation: how to build, test or run " +
            "it, a convention it follows, a pitfall you ran into, something the user asked you to always do. One short fact per call, " +
            "only when a later session would need it. Do not save what the project instructions already say, the state of the " +
            "current task, credentials, API keys, personal secrets, or what you plan to do next. To correct a saved note, pass part of its text as replaces.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("note", Schema.String("The fact, in one sentence."), true),
            ("replaces", Schema.String("Part of the text of a saved note that this one replaces."), false));

        public string Summarize(ToolArgs args)
        {
            var note = (args.GetString("note") ?? "").Replace('\n', ' ').Trim();
            return "remember " + (note.Length <= 80 ? note : note.Substring(0, 77) + "...");
        }

        public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            bool saved = _memory.Save(args.RequireString("note"), args.GetString("replaces"), out var message);
            return Task.FromResult(saved ? ToolResult.Ok(message) : ToolResult.Error(message));
        }
    }
}
