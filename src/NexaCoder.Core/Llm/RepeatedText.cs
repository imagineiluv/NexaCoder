using System.Linq;
using System.Text;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Notices that a model writes the same sentences again and again. It does not get out of that by itself: it goes on up to
    /// the output limit, and when it is asked to continue there, it continues with the same sentences.
    /// </summary>
    public static class RepeatedText
    {
        /// <summary>What <see cref="ChatResponse.FinishReason"/> says when the client stopped such a reply.</summary>
        public const string FinishReason = "repetition";

        const int MinPeriod = 20;
        const int MaxPeriod = 1000;
        const int Copies = 3;
        const int MinLength = 400;
        const int MinWords = 3;

        /// <summary>
        /// The length of the text up to the end of the first copy when it ends with the same part at least three times in a row,
        /// word for word; else null. Lines of a table or of dashes do not count.
        /// </summary>
        public static int? FirstCopyEnd(StringBuilder text)
        {
            if (SameCharacterFrom(text) is { } from) return from;
            int start = System.Math.Max(0, text.Length - (Copies * MaxPeriod + MinLength));
            var tail = text.ToString(start, text.Length - start);
            int last = tail.Length - 1;
            for (int period = MinPeriod; period <= MaxPeriod && period * Copies <= tail.Length; period++)
            {
                int same = 0;
                while (last - same - period >= 0 && tail[last - same] == tail[last - same - period]) same++;
                if (same < period * (Copies - 1) || same + period < MinLength) continue;
                var unit = tail.Substring(tail.Length - period);
                return unit.Split((char[]?)null).Count(w => w.Any(char.IsLetter)) >= MinWords ? SentenceEnd(text, text.Length - same) : null;
            }

            return null;
        }

        const int MinBlank = 60;
        const int MinBlankLines = 5;

        /// <summary>
        /// The length of the text without the white space at its end when that is nothing but line after line without a letter; else null. Held to JSON by the
        /// server, an 8B model that began with "{" and a line break wrote blank lines from there on: they are always allowed, and are what came before.
        /// </summary>
        public static int? BlankEnd(StringBuilder text)
        {
            int end = text.Length, lines = 0;
            while (end > 0 && char.IsWhiteSpace(text[end - 1])) if (text[--end] == '\n') lines++;
            return text.Length - end >= MinBlank && lines >= MinBlankLines ? end : null;
        }

        /// <summary>The text before the first copy can end like the copies do, and the place is some letters early then: on to the end of the sentence.</summary>
        static int SentenceEnd(StringBuilder text, int at)
        {
            const int Reach = 40;
            for (int end = System.Math.Max(at, 2); end < text.Length && end <= at + Reach; end++)
            {
                if (text[end - 1] == '\n' || (char.IsWhiteSpace(text[end - 1]) && ".!?:".IndexOf(text[end - 2]) >= 0)) return end;
            }

            return at;
        }

        /// <summary>
        /// Where a run of one character starts that is far longer than any line drawn with it; else null. A server whose cache
        /// or weights are broken writes "!!!!" without end (GLM-5.3-Flash on SGLang 0.5.23).
        /// </summary>
        static int? SameCharacterFrom(StringBuilder text)
        {
            const int Longest = 3000;
            if (text.Length < Longest || char.IsWhiteSpace(text[text.Length - 1])) return null;
            int at = text.Length - 1;
            while (at > 0 && text[at - 1] == text[text.Length - 1]) at--;
            return text.Length - at >= Longest ? at : null;
        }
    }
}
