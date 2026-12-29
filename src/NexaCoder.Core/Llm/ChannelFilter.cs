using System;
using System.Text;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Splits what Muse Glimmer writes when the server does not do it: messages one after another, each with the one it is for.
    /// " to=self&lt;|message|&gt;reasoning&lt;|eom|&gt;&lt;|start|&gt;assistant to=user&lt;|message|&gt;answer&lt;|eot|&gt;"; what is for
    /// a tool is its call. Most servers leave the special tokens out of the text: "to=selfreasoningassistant to=useranswer".
    /// A reply that does not start like this goes through as it is.
    /// </summary>
    public sealed class ChannelFilter
    {
        const string To = @"to=(?:(?<to>[\w.:-]+)<\|message\|>|(?<to>self|user)|(?<to>[\w.:-]+)(?=\s*<atem:))";
        const RegexOptions Options = RegexOptions.CultureInvariant;
        static readonly Regex First = new(@"^\s*(?:<\|start\|>)?(?:assistant)?\s*" + To, Options);
        static readonly Regex Next = new(@"\s*(?:<\|eom\|>|<\|eot\|>)?\s*(?:<\|start\|>)?assistant " + To, Options);
        static readonly Regex End = new(@"\s*(?:<\|eom\|>|<\|eot\|>)\s*$", Options);
        static readonly string[] Starts = { "<|start|>assistant to=", "assistant to=", "to=" };

        const string Message = "<|message|>";

        // The longest header with a tool's name, which may come in pieces.
        const int MaxHeader = 120;

        enum State { Start, Plain, Self, Other }

        State _state;
        string _pending = "";

        public (string Visible, string Reasoning) Push(string chunk) => Take(chunk, last: false);

        public (string Visible, string Reasoning) Flush() => Take("", last: true);

        (string Visible, string Reasoning) Take(string chunk, bool last)
        {
            if (_state == State.Plain) return (chunk, "");
            var text = _pending + chunk;
            _pending = "";
            if (_state == State.Start)
            {
                var first = First.Match(text);
                if (!first.Success || (!last && MayGoOn(text, first)))
                {
                    if (!last && MayStart(text))
                    {
                        _pending = text;
                        return ("", "");
                    }

                    _state = State.Plain;
                    return (text, "");
                }

                Enter(first);
                text = text.Substring(first.Length);
            }

            var visible = new StringBuilder();
            var reasoning = new StringBuilder();
            while (true)
            {
                var next = Next.Match(text);
                if (!next.Success || (!last && MayGoOn(text, next))) break;
                Add(text.Substring(0, next.Index));
                Enter(next);
                text = text.Substring(next.Index + next.Length);
            }

            if (last)
            {
                Add(End.Replace(text, ""));
                return (visible.ToString(), reasoning.ToString());
            }

            int keep = Math.Min(MaxHeader, text.Length);
            Add(text.Substring(0, text.Length - keep));
            _pending = text.Substring(text.Length - keep);
            return (visible.ToString(), reasoning.ToString());

            void Add(string part) => (_state == State.Self ? reasoning : visible).Append(part);
        }

        void Enter(Match header) => _state = header.Groups["to"].Value == "self" ? State.Self : State.Other;

        /// <summary>After "to=user" the token that ends the header may still come.</summary>
        static bool MayGoOn(string text, Match header) =>
            !header.Value.EndsWith(Message, StringComparison.Ordinal) && Message.StartsWith(text.Substring(header.Index + header.Length), StringComparison.Ordinal);

        static bool MayStart(string text)
        {
            var begun = text.TrimStart();
            if (begun.Length > MaxHeader) return false;
            foreach (var start in Starts)
            {
                if (start.StartsWith(begun, StringComparison.Ordinal) || begun.StartsWith(start, StringComparison.Ordinal)) return true;
            }

            return false;
        }
    }
}
