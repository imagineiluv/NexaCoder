using System;
using System.Collections.Generic;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Tells the model where it stands with the steps of one request (agent.maxSteps): when many are gone and the change that
    /// was asked for is not made, and when few are left. Without it a model reads on to be sure, long after it knows the
    /// cause, and at the limit can only describe the fix.
    /// </summary>
    internal sealed class StepBudget
    {
        /// <summary>With fewer steps than this the notes would only be in the way.</summary>
        const int Smallest = 12;

        /// <summary>Tools that can only find more to read. Not read: the text of the place is needed for the edit.</summary>
        static readonly HashSet<string> Searching = new(StringComparer.Ordinal)
        {
            "glob", "grep", "outline", "find_symbol", "find_references", "explore", "compare_projects", "wiki_search", "wiki_read", "web_search", "web_fetch",
        };

        readonly int _max;
        readonly bool _wantsChange;
        readonly bool _stopsSearch;
        int _asked;
        bool _saidLeft;

        /// <param name="wantsChange">The request asks for a change of the code.</param>
        /// <param name="stopsSearch">The last quarter of the steps is for the change (see <see cref="ChangeNow"/>).</param>
        public StepBudget(int maxSteps, bool wantsChange, bool stopsSearch = false)
        {
            _max = maxSteps;
            _wantsChange = wantsChange;
            _stopsSearch = stopsSearch;
        }

        /// <summary>
        /// Three quarters of the steps are gone and nothing is changed: no more searching until something is. A small model
        /// names the cause and still looks for more, until the limit stops it with nothing done.
        /// </summary>
        public bool ChangeNow(int step, bool changed) => _stopsSearch && _wantsChange && !changed && _max >= Smallest && step * 4 > _max * 3;

        public static bool Searches(string tool) => Searching.Contains(tool);

        public string Refusal(string tool, int step) =>
            $"{tool} is not offered any more: step {step} of {_max}, and nothing is changed yet. Make the change now at the most likely place of those you " +
            "read; build and test show what is wrong with it, and after the change you can search again. If you do not know the cause, say so in your answer.";

        /// <summary>The note to add to the results of a step, or null when there is nothing to say.</summary>
        /// <param name="changed">This request changed a file.</param>
        public string? After(int step, bool changed)
        {
            int left = _max - step;
            if (_max < Smallest || left <= 0) return null;
            bool missing = _wantsChange && !changed;
            if (!_saidLeft && left <= Math.Max(3, _max / 8))
            {
                _saidLeft = true;
                return $"{left} steps are left for this request, then it stops. " +
                       (missing ? "Nothing is changed yet: make the change now, with what you know, then build. " : "Do only what is still missing. ") +
                       "Keep the last step for your answer.";
            }

            // After half of the steps, and once more after three quarters.
            if (!missing || _asked == 2 || step * 4 < _max * (2 + _asked)) return null;
            _asked++;
            return $"{step} of {_max} steps are used and nothing is changed yet. When you know the cause or the place, make the change now: " +
                   "build and test show what is still wrong with it. " +
                   (ChangeNow(step + 1, changed) ? "Until something is changed you can only read, edit, build and test, not search." : "Otherwise look only at what you have not read yet.");
        }
    }
}
