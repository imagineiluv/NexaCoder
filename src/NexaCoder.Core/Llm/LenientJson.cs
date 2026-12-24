using System;
using System.Text;
using System.Text.Encodings.Web;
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
    /// Quotes inside a string that were not escaped are for <see cref="UnescapedQuotes"/>, which has to know the arguments.
    /// </summary>
    public static class LenientJson
    {
        static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        static readonly JsonReaderOptions ReaderOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

        static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>Parses <paramref name="json"/>, repairing it when needed; throws the error of the text as given when that fails too.</summary>
        public static JsonNode? Parse(string json)
        {
            try
            {
                return JsonNode.Parse(json, documentOptions: DocumentOptions);
            }
            catch (JsonException error)
            {
                var bytes = Encoding.UTF8.GetBytes(RepairStrings(json));
                var reader = new Utf8JsonReader(bytes, ReaderOptions);
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(ref reader);
                }
                catch (JsonException)
                {
                    throw error;
                }

                int end = (int)reader.BytesConsumed;
                if (CutAtQuote(Encoding.UTF8.GetString(bytes, end, bytes.Length - end))) throw error;
                return node;
            }
        }

        /// <summary>
        /// Parses the arguments of a tool call: an object, also when it was encoded twice ("{\"path\": \"a.cs\"}").
        /// No text at all is an empty object.
        /// </summary>
        public static JsonObject ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
            var node = Parse(json);
            if (node is JsonValue v && v.TryGetValue<string>(out var inner)) node = Parse(inner);
            return node as JsonObject ?? throw new JsonException("expected a JSON object");
        }

        /// <summary>Writes arguments the way a model should have: a quote as \", other letters than English as they are.</summary>
        internal static string Write(JsonObject arguments) => arguments.ToJsonString(WriteOptions);

        /// <summary>Whether the text is the beginning of an object that never ends: the reply had no room for the rest.</summary>
        public static bool IsUnfinished(string json)
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(RepairStrings(json)), isFinalBlock: false, new JsonReaderState(ReaderOptions));
            try
            {
                while (reader.Read())
                {
                }
            }
            catch (JsonException)
            {
                return false; // wrong, not only cut
            }

            return reader.CurrentDepth > 0;
        }

        /// <summary>
        /// Whether what follows the value shows that it ended too early, at a quote inside a string that was not escaped:
        /// {"new_string": "Write("}");"} is not the text "Write(".
        /// </summary>
        static bool CutAtQuote(string rest)
        {
            rest = rest.TrimStart(' ', '\t', '\r', '\n', '}', ']').TrimEnd();
            return rest.Length > 1 && rest[0] == '"';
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
                    int length = EscapeLength(json, i);
                    if (length == 0)
                    {
                        sb.Append(@"\\");
                    }
                    else
                    {
                        sb.Append(json, i, length);
                        i += length - 1;
                    }
                }
                else if (c < ' ')
                {
                    sb.Append(Escape(c));
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        /// <summary>The length of the JSON escape that the backslash at <paramref name="i"/> starts; 0 when it starts none.</summary>
        internal static int EscapeLength(string json, int i)
        {
            char next = i + 1 < json.Length ? json[i + 1] : '\0';
            if (next == 'u') return IsHex(json, i + 2, 4) ? 6 : 0;
            return next != '\0' && "\"\\/bfnrt".IndexOf(next) >= 0 ? 2 : 0;
        }

        /// <summary>A control character, as a JSON string has to have it.</summary>
        internal static string Escape(char control) => control switch
        {
            '\n' => @"\n",
            '\r' => @"\r",
            '\t' => @"\t",
            _ => @"\u" + ((int)control).ToString("x4"),
        };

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
