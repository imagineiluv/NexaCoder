using System;
using System.Globalization;

namespace NexaCoder.Core.Llm
{
    /// <summary>Reads what a user types for the longest reply (llm.maxOutputTokens): "8192", "8,192", "16k", or "default" (or nothing) for what the settings say.</summary>
    public static class OutputLimit
    {
        /// <summary>Below this not even a short tool call fits.</summary>
        public const int Smallest = 256;

        /// <summary>
        /// False when <paramref name="text"/> is no limit this context window has room for; <paramref name="error"/> says why.
        /// <paramref name="tokens"/> is null for "default" and for nothing.
        /// </summary>
        public static bool TryRead(string text, int contextWindow, out int? tokens, out string error)
        {
            tokens = null;
            error = "";
            var typed = text.Trim().Replace(",", "").Replace("_", "").Replace(" ", "").ToLowerInvariant();
            if (typed.Length == 0 || typed is "default" or "auto") return true;

            int unit = typed.EndsWith("k", StringComparison.Ordinal) ? 1024 : 1;
            var digits = unit == 1 ? typed : typed.Substring(0, typed.Length - 1);
            if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                error = $"\"{text.Trim()}\" is not a number of tokens. Type one such as 8192 or 8k, or nothing for the default.";
                return false;
            }

            if (number > contextWindow || number * unit > contextWindow)
            {
                error = $"At most {Format(contextWindow)}: that is the whole context window (llm.contextWindow).";
                return false;
            }

            if (number * unit < Smallest)
            {
                error = $"At least {Format(Smallest)} tokens: less cuts off even a short answer.";
                return false;
            }

            tokens = (int)number * unit;
            return true;
        }

        /// <summary>"8,192", whatever the language of Windows.</summary>
        public static string Format(int tokens) => tokens.ToString("N0", CultureInfo.InvariantCulture);
    }
}
