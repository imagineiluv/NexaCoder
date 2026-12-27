using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// The one line of a check's output that says what was wrong. It stays when the output goes: without it a small model writes
    /// "the check passed" in its summary, and looks for the cause of the next failure everywhere but where the check had named it.
    /// </summary>
    internal static class ToolGist
    {
        /// <summary>Enough for a message that also says how to put it right: cut before that, it says nothing the model did not know.</summary>
        const int MaxChars = 700;

        /// <summary>Their output is code, places and pages: the word "error" in it says nothing about how the call went.</summary>
        static readonly HashSet<string> Looks = new(StringComparer.Ordinal)
        {
            "read", "grep", "glob", "outline", "find_symbol", "find_references", "compare_projects", "changes", "web_fetch", "web_search",
            "wiki_read", "wiki_search", "skill", "edit", "write", "replace_symbol", "rename_symbol", "todo_write", "remember",
        };

        static readonly Regex Wrong = new(@"\b(?:errors?|fail(?:s|ed|ure|ures)?|fatal|exception)\b|오류|실패", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>"0 errors", "Failed: 0", "오류 0개": the line that says that nothing was wrong.</summary>
        static readonly Regex Nothing = new(@"\b(?:0|no) (?:errors?|fail(?:ed|ures?))\b|\b(?:errors?|fail(?:ed|ures?))\W{1,3}0\b|(?:오류|실패)\W{0,8}0(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The first line of the output of a build, a test, a command or an MCP tool that names an error, or null.</summary>
        public static string? Of(string? tool, string? output)
        {
            if (tool is null || string.IsNullOrEmpty(output) || Looks.Contains(ToolRegistry.CanonicalName(tool))) return null;
            var line = output!.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => Wrong.IsMatch(Nothing.Replace(l, "")));
            return line is null ? null : line.Length > MaxChars ? line.Substring(0, MaxChars) + "..." : line;
        }

        /// <summary>The same for a message of the conversation, unless the same call was made again later: then that result counts.</summary>
        public static string? Of(IReadOnlyList<ChatMessage> history, int index)
        {
            if (Of(history[index].ToolName, history[index].Content) is not { } gist) return null;
            var call = CallOf(history, index);
            for (int i = index + 1; call is not null && i < history.Count; i++)
            {
                if (history[i].Role == Roles.Tool && CallOf(history, i) == call) return null;
            }

            return gist;
        }

        static string? CallOf(IReadOnlyList<ChatMessage> history, int index)
        {
            for (int i = index - 1; i >= 0; i--)
            {
                if (history[i].ToolCalls?.FirstOrDefault(c => c.Id == history[index].ToolCallId) is { } call) return call.Name + "\n" + call.Arguments;
            }

            return null;
        }
    }
}
