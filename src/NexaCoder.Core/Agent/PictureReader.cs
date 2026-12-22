using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Has a second model (llm.visionModel) put an attached picture into words, for a main model that cannot see it. The picture
    /// is described with the request in view, so what the user asks about is not left out.
    /// </summary>
    public sealed class PictureReader
    {
        const string SystemPrompt =
            "You describe a picture for a coding assistant that cannot see it and has only your words. Write in this order:\n" +
            "1. One line: what it is (a screenshot of which program, an error dialog, a diagram, a photo).\n" +
            "2. All readable text that matters, copied exactly in its own language: messages, code, names, numbers, file names and line numbers.\n" +
            "3. What is where: windows, controls and their state (selected, disabled, empty, cut off), or the parts of a diagram and how they are connected.\n" +
            "4. What stands out with regard to the user's request.\n" +
            "Write only what can be seen. Where something cannot be read, write [unreadable]. Do not carry out the request and do not suggest changes.";

        readonly ILlmClient _llm;

        public PictureReader(ILlmClient llm, string model)
        {
            _llm = llm;
            Model = model;
        }

        public string Model { get; }

        /// <summary>The description. Throws LlmException when the server fails or answers with nothing.</summary>
        public async Task<string> DescribeAsync(ChatImage image, string request, AgentSession session, CancellationToken cancellationToken)
        {
            var question = ChatMessage.User("The user's request to the assistant:\n" + request.Trim() + "\n\nDescribe the picture " + image.Path + ".");
            question.Images = new[] { image };
            var answer = await _llm.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.System(SystemPrompt), question } }, null, cancellationToken);
            if (answer.Usage is { } usage) session.AddSideUsage(usage);
            var text = answer.Content.Trim();
            return text.Length > 0 ? text : throw new LlmException("the answer was empty");
        }
    }
}
