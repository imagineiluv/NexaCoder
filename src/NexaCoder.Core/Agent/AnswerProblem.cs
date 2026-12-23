namespace NexaCoder.Core.Agent
{
    /// <summary>Something an answer says that is not so (see <see cref="CodingAgent.CheckAnswer"/>).</summary>
    public sealed class AnswerProblem
    {
        public AnswerProblem(string note, string notice)
        {
            Note = note;
            Notice = notice;
        }

        /// <summary>For the model.</summary>
        public string Note { get; }

        /// <summary>For the user.</summary>
        public string Notice { get; }
    }
}
