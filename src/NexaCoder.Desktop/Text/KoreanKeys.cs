using System.Linq;
using System.Text;

namespace NexaCoder.Desktop.Text
{
    /// <summary>What was typed with the Korean input method left on, as the keys that were pressed: "/ㅡ체" is "/mcp".</summary>
    public static class KoreanKeys
    {
        static readonly string[] First = "r R s e E f a q Q t T d w W c z x v g".Split(' ');
        static readonly string[] Vowel = "k o i O j p u P h hk ho hl y n nj np nl b m ml l".Split(' ');
        static readonly string[] Last = " r R rt s sw sg e f fr fa fq ft fx fv fg a q qt t T d w c z x v g".Split(' ');

        /// <summary>The single letters from U+3131 (ㄱ) to U+3163 (ㅣ).</summary>
        static readonly string[] Letters = "r R rt s sw sg e E f fr fa fq ft fx fv fg a q Q qt t T d w W c z x v g".Split(' ').Concat(Vowel).ToArray();

        public static bool HasHangul(string text) => text.Any(c => IsSyllable(c) || IsLetter(c));

        public static string ToLatin(string text)
        {
            var sb = new StringBuilder();
            foreach (char c in text)
            {
                if (IsSyllable(c))
                {
                    int index = c - '\uAC00';
                    sb.Append(First[index / (21 * 28)]).Append(Vowel[index / 28 % 21]).Append(Last[index % 28]);
                }
                else if (IsLetter(c)) sb.Append(Letters[c - '\u3131']);
                else sb.Append(c);
            }

            return sb.ToString();
        }

        static bool IsSyllable(char c) => c >= '\uAC00' && c <= '\uD7A3';

        static bool IsLetter(char c) => c >= '\u3131' && c <= '\u3163';
    }
}
