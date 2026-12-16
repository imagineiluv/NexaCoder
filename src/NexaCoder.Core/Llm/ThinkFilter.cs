using System;
using System.Linq;
using System.Text;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Splits streamed content into visible text and &lt;think&gt;...&lt;/think&gt; reasoning.
    /// Tags may be split across chunks, so a possible partial tag at the end of a chunk is held back.
    /// </summary>
    public sealed class ThinkFilter
    {
        const string Open = "<think>";
        const string Close = "</think>";

        bool _inside;
        string _pending = "";

        public (string Visible, string Reasoning) Push(string chunk)
        {
            var s = _pending + chunk;
            _pending = "";
            var visible = new StringBuilder();
            var reasoning = new StringBuilder();
            int i = 0;
            while (i < s.Length)
            {
                var tag = _inside ? Close : Open;
                var target = _inside ? reasoning : visible;
                int idx = s.IndexOf(tag, i, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    target.Append(s, i, idx - i);
                    i = idx + tag.Length;
                    _inside = !_inside;
                    continue;
                }

                int keep = PartialTagSuffix(s, i, tag);
                target.Append(s, i, s.Length - i - keep);
                _pending = s.Substring(s.Length - keep);
                break;
            }

            return (visible.ToString(), reasoning.ToString());
        }

        public (string Visible, string Reasoning) Flush()
        {
            var p = _pending;
            _pending = "";
            return _inside ? ("", p) : (p, "");
        }

        /// <summary>
        /// Some chat templates open the think block in the prompt, so the output only contains "&lt;/think&gt;".
        /// </summary>
        public static (string Visible, string Reasoning) SplitUnopened(string content)
        {
            int close = content.IndexOf(Close, StringComparison.Ordinal);
            if (close < 0 || content.Contains(Open, StringComparison.Ordinal)) return (content, "");
            return (content.Substring((close + Close.Length)), content.Substring(0, close));
        }

        static int PartialTagSuffix(string s, int start, string tag)
        {
            for (int k = Math.Min(tag.Length - 1, s.Length - start); k > 0; k--)
            {
                if (string.CompareOrdinal(s, s.Length - k, tag, 0, k) == 0) return k;
            }

            return 0;
        }
    }
}
