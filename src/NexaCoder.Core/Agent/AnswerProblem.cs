namespace NexaCoder.Core.Agent
{
    /// <summary>Something an answer says that is not so, or that the model cannot know (see <see cref="CodingAgent.CheckAnswer"/>).</summary>
    public sealed class AnswerProblem
    {
        public AnswerProblem(string note, string notice)
        {
            Note = note;
            Notice = notice;
        }

        /// <summary>For the model.</summary>
        public string Note { get; }

        /// <summary>
        /// For the model in a small context, when the answer can stand: it then writes only what is wrong or missing. A slow model took
        /// as long for the whole answer again as for the first, and left out half of it.
        /// </summary>
        public string? NoteForMore { get; set; }

        /// <summary>For the user.</summary>
        public string Notice { get; }

        /// <summary>What it counts as in <see cref="Tools.AgentStats"/>.</summary>
        public string Statistic { get; set; } = Tools.AgentStats.AnswerMissingClaim;
    }
}
