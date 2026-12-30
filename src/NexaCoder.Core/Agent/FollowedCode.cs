namespace NexaCoder.Core.Agent
{
    /// <summary>What goes with a request to explain code (see <see cref="CodingAgent.Follow"/>).</summary>
    public sealed class FollowedCode
    {
        public FollowedCode(string note, bool hasCode)
        {
            Note = note;
            HasCode = hasCode;
        }

        /// <summary>For the model: how the code is connected, and how to go on from there.</summary>
        public string Note { get; }

        /// <summary>Real code is in the note, so an answer made from it is no guess.</summary>
        public bool HasCode { get; }

        /// <summary>What the answer has to say; it is told once more just before the answer when there is no room to read on.</summary>
        public string? Answer { get; init; }
    }
}
