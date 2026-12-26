using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent
{
    /// <summary>What the compiler says about a changed C# file as it is now.</summary>
    /// <param name="Errors">Its compile errors as text for the model. Null together with <paramref name="Compiles"/> being false: it cannot be told.</param>
    /// <param name="Codes">The codes of all that the compiler says about it, warnings too.</param>
    public sealed record CompiledFile(string File, bool Compiles, string? Errors, IReadOnlyCollection<string> Codes);

    /// <summary>
    /// Goes under a summary in the middle of a request: whether the changed files compile. The summary keeps errors that are solved long ago ("Build fails with CS0111"), and the next one
    /// copies them from it. In an evaluation run an 8B model looked for a second Dispose that was gone, through two summaries, until its time was up.
    /// </summary>
    internal static class CompileState
    {
        const int MaxErrorChars = 600;
        const int MaxCodes = 6;

        static readonly Regex Code = new(@"\bCS\d{4}\b", RegexOptions.CultureInvariant);

        /// <param name="solved">Whether the summary names errors that are not there any more.</param>
        public static string? Describe(string summary, IReadOnlyList<CompiledFile> files, out bool solved)
        {
            solved = false;
            if (!files.Any(f => f.Compiles || f.Errors is not null)) return null;
            var sb = new StringBuilder("Whether the changed C# files compile, checked just now:\n");
            foreach (var file in files)
            {
                if (file.Compiles) sb.Append("- ").Append(file.File).Append(": yes, without an error\n");
                else if (file.Errors is { } errors) sb.Append("- ").Append(file.File).Append(": no\n").Append(errors.Length > MaxErrorChars ? errors.Substring(0, MaxErrorChars) + "..." : errors).Append('\n');
            }

            if (files.All(f => f.Compiles))
            {
                var there = new HashSet<string>(files.SelectMany(f => f.Codes), StringComparer.Ordinal);
                var gone = Code.Matches(summary).Cast<Match>().Select(m => m.Value).Distinct().Where(c => !there.Contains(c)).Take(MaxCodes).ToList();
                solved = gone.Count > 0;
                if (solved) sb.Append($"None of these files has {string.Join(" or ", gone)} now, whatever the summary says: do not look for {(gone.Count == 1 ? "it" : "them")} there. Go on with what the request still needs.\n");
            }

            return sb.ToString().TrimEnd();
        }
    }
}
