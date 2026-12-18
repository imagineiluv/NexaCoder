using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Reads JSON that a model wrote itself, such as the arguments of a tool call. Valid JSON (with comments and trailing commas)
    /// is read as it is. The mistakes models often make are repaired:
    /// a backslash that starts no JSON escape (a regex "\s", a Windows path "src\Services") is a backslash,
    /// a line break or tab inside a string is an escaped one,
    /// and what follows the first complete value (the same object again, a stray "}") is ignored.
    /// </summary>
    public static class LenientJson
    {
        static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        static readonly JsonReaderOptions ReaderOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

        /// <summary>Parses <paramref name="json"/>, repairing it when needed; throws the error of the text as given when that fails too.</summary>
        public static JsonNode? Parse(string json)
        {
            try
            {
                return JsonNode.Parse(json, documentOptions: DocumentOptions);
            }
            catch (JsonException error)
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(RepairStrings(json)), ReaderOptions);
                try
                {
                    return JsonNode.Parse(ref reader);
                }
                catch (JsonException)
                {
                    throw error;
                }
            }
        }

        /// <summary>Escapes what JSON does not allow inside strings: a backslash that starts no escape, and control characters.</summary>
        static string RepairStrings(string json)
        {
            var sb = new StringBuilder(json.Length + 16);
            bool inString = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (!inString || c == '"')
                {
                    if (c == '"') inString = !inString;
                    sb.Append(c);
                }
                else if (c == '\\')
                {
                    char next = i + 1 < json.Length ? json[i + 1] : '\0';
                    if (next != '\0' && "\"\\/bfnrt".IndexOf(next) >= 0 || next == 'u' && IsHex(json, i + 2, 4))
                    {
                        sb.Append(c).Append(next);
                        i++;
                    }
                    else
                    {
                        sb.Append(@"\\");
                    }
                }
                else if (c < ' ')
                {
                    sb.Append(c switch
                    {
                        '\n' => @"\n",
                        '\r' => @"\r",
                        '\t' => @"\t",
                        _ => @"\u" + ((int)c).ToString("x4"),
                    });
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        static bool IsHex(string s, int start, int count)
        {
            if (start + count > s.Length) return false;
            for (int i = start; i < start + count; i++)
            {
                if (!Uri.IsHexDigit(s[i])) return false;
            }

            return true;
        }
    }
}
