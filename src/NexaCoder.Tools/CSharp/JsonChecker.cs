using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Whether a JSON file is still JSON after an edit. An 8B model changed one line of a workflow and sent the lines below it once more; the file could
    /// not be read any more, and none of its next ten calls put that right. Comments and commas at the end are allowed, as settings files have them.
    /// </summary>
    public static class JsonChecker
    {
        public static bool IsJson(string path) => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether the text is a whole JSON object or array, whatever the name of its file: programs give such files endings of their own.</summary>
        public static bool IsValid(string text) => Begins(text) && Errors(text).Count == 0;

        /// <summary>The first error of the text, at most one: what follows it cannot be read. A name that an object has twice is one too, for only the last of the two counts.</summary>
        public static IReadOnlyList<SyntaxProblem> Errors(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 256 });
            var names = new Stack<Dictionary<string, int>>();
            try
            {
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.StartObject) names.Push(new Dictionary<string, int>(StringComparer.Ordinal));
                    else if (reader.TokenType == JsonTokenType.EndObject) names.Pop();
                    else if (reader.TokenType == JsonTokenType.PropertyName)
                    {
                        var (line, column) = Place(bytes, (int)reader.TokenStartIndex);
                        var name = reader.GetString() ?? "";
                        if (names.Peek().TryGetValue(name, out int first)) return Problem(line, column, $"\"{name}\" is there twice in the same object, first in line {first}");
                        names.Peek().Add(name, line);
                    }
                }

                return Array.Empty<SyntaxProblem>();
            }
            catch (JsonException ex)
            {
                // "... LineNumber: 10 | BytePositionInLine: 2.", both counted from 0.
                int details = ex.Message.IndexOf(" LineNumber:", StringComparison.Ordinal);
                return Problem((int)(ex.LineNumber ?? 0) + 1, (int)(ex.BytePositionInLine ?? 0) + 1, details < 0 ? ex.Message : ex.Message.Substring(0, details));
            }
        }

        static bool Begins(string text) => text.FirstOrDefault(c => !char.IsWhiteSpace(c) && c != '\uFEFF') is '{' or '[';

        static IReadOnlyList<SyntaxProblem> Problem(int line, int column, string message) => new[] { new SyntaxProblem(line, column, "JSON", message) };

        static (int Line, int Column) Place(byte[] bytes, int at)
        {
            int line = 1, start = 0;
            for (int i = 0; i < at; i++)
            {
                if (bytes[i] != (byte)'\n') continue;
                line++;
                start = i + 1;
            }

            return (line, at - start + 1);
        }
    }
}
