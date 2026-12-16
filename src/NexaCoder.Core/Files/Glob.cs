using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Files
{
    /// <summary>Glob matching on '/'-separated paths: *, **, ?, [abc], {a,b}.</summary>
    public static class Glob
    {
        static readonly ConcurrentDictionary<(string, bool), Regex> Cache = new();

        public static bool IsMatch(string pattern, string path, bool ignoreCase = true) =>
            ToRegex(pattern, ignoreCase).IsMatch(path.Replace('\\', '/'));

        public static Regex ToRegex(string pattern, bool ignoreCase = true) =>
            Cache.GetOrAdd((pattern, ignoreCase), key => new Regex(
                "^" + Translate(key.Item1) + "$",
                (key.Item2 ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant));

        /// <summary>Translates a glob into a regex body (without anchors).</summary>
        public static string Translate(string glob)
        {
            var sb = new StringBuilder();
            int braceDepth = 0;
            for (int i = 0; i < glob.Length; i++)
            {
                char c = glob[i];
                switch (c)
                {
                    case '*':
                        if (i + 1 < glob.Length && glob[i + 1] == '*')
                        {
                            bool segmentStart = i == 0 || glob[i - 1] == '/';
                            if (segmentStart && i + 2 < glob.Length && glob[i + 2] == '/')
                            {
                                sb.Append("(?:.*/)?");
                                i += 2;
                            }
                            else
                            {
                                sb.Append(".*");
                                i += 1;
                            }
                        }
                        else
                        {
                            sb.Append("[^/]*");
                        }

                        break;
                    case '?':
                        sb.Append("[^/]");
                        break;
                    case '[':
                        int end = glob.IndexOf(']', i + 1);
                        if (end > i + 1)
                        {
                            var cls = glob.Substring(i + 1, end - i - 1).Replace("\\", "\\\\");
                            if (cls.StartsWith('!')) cls = "^" + cls.Substring(1);
                            sb.Append('[').Append(cls).Append(']');
                            i = end;
                        }
                        else
                        {
                            sb.Append("\\[");
                        }

                        break;
                    case '{':
                        braceDepth++;
                        sb.Append("(?:");
                        break;
                    case '}' when braceDepth > 0:
                        braceDepth--;
                        sb.Append(')');
                        break;
                    case ',' when braceDepth > 0:
                        sb.Append('|');
                        break;
                    case '\\' when i + 1 < glob.Length:
                        sb.Append(Regex.Escape(glob[++i].ToString()));
                        break;
                    default:
                        sb.Append(Regex.Escape(c.ToString()));
                        break;
                }
            }

            while (braceDepth-- > 0) sb.Append(')');
            return sb.ToString();
        }
    }
}
