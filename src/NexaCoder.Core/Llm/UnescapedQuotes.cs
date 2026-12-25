using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Reads the arguments of a tool call whose strings hold code with quotes that were not escaped, as in
    /// {"path": "a.cs", "new_string": "throw new X($"No {name}.");"}, which small models write often.
    /// The first such quote opens a text of that code and the next one closes it; a quote outside of these texts that is followed
    /// by the next argument, or by the end of the arguments, ends the string. What can be read in more than one way is refused,
    /// because the result is written to a file: an escape inside such a text ("\n" may be the code's or JSON's), a text that
    /// stays open, or one that seems to end where another argument begins. A text with only one of its two quotes escaped is
    /// read when there is no other quote on its line, and so is one of quotes only, as the code writes it: "\"".
    /// </summary>
    sealed class UnescapedQuotes
    {
        const int MaxDepth = 16;

        enum Literal
        {
            None,

            /// <summary>Inside a text of the code that began with a quote that was not escaped.</summary>
            Open,

            /// <summary>Inside a text of the code whose quotes are escaped as they should be.</summary>
            Escaped,
        }

        readonly string _json;
        readonly ICollection<string> _names;
        readonly StringBuilder _out;
        readonly List<char> _open = new();
        readonly Stack<HashSet<string>> _seen = new();
        int _i;
        bool _repaired;

        UnescapedQuotes(string json, ICollection<string> names)
        {
            _json = json;
            _names = names;
            _out = new StringBuilder(json.Length + 16);
        }

        /// <summary>The object, or null when that is not what is wrong with the text, or when its meaning is not certain.</summary>
        /// <param name="names">The names the arguments of the tool can have.</param>
        public static JsonObject? Repair(string json, ICollection<string> names)
        {
            var reader = new UnescapedQuotes(json, names);
            if (!reader.Value() || !reader._repaired || !reader.Ends(reader._i, -1, anyName: true)) return null;
            try
            {
                return JsonNode.Parse(reader._out.ToString()) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        bool Value()
        {
            SkipSpace();
            if (_i >= _json.Length || _open.Count >= MaxDepth) return false;
            switch (_json[_i])
            {
                case '{':
                    return Items('}', Property);
                case '[':
                    return Items(']', Value);
                case '"':
                    return _open.Count > 0 && Text();
                default:
                    int start = _i; // a number, true, false or null
                    while (_i < _json.Length && (char.IsLetterOrDigit(_json[_i]) || "+-.".IndexOf(_json[_i]) >= 0)) _out.Append(_json[_i++]);
                    return _i > start;
            }
        }

        /// <summary>An object or array: its items with commas between them.</summary>
        bool Items(char close, Func<bool> item)
        {
            _open.Add(_json[_i]);
            _seen.Push(new HashSet<string>(StringComparer.Ordinal));
            _out.Append(_json[_i++]);
            for (bool first = true; ; first = false)
            {
                SkipSpace();
                bool comma = !first && At(_i, ',');
                if (comma)
                {
                    _i++;
                    SkipSpace();
                }

                if (At(_i, close))
                {
                    _out.Append(close);
                    _i++;
                    _open.RemoveAt(_open.Count - 1);
                    _seen.Pop();
                    return true;
                }

                if (!first && !comma) return false;
                if (comma) _out.Append(',');
                if (!item()) return false;
            }
        }

        bool Property()
        {
            if (Key(_i) is not { } key || !_seen.Peek().Add(key.Name)) return false;
            _out.Append('"').Append(key.Name).Append("\":");
            _i = key.End;
            return Value();
        }

        bool Text()
        {
            var literal = Literal.None;
            bool verbatim = false; // @"...", where a backslash is one and a line break does not end the text
            _out.Append('"');
            for (_i++; _i < _json.Length; _i++)
            {
                char c = _json[_i];
                if (c == '\\')
                {
                    int length = LenientJson.EscapeLength(_json, _i);
                    if (length == 0)
                    {
                        _out.Append(@"\\");
                        continue;
                    }

                    bool character = At(_i - 1, '\'') && At(_i + length, '\''); // '\n', which has to be '\\n'
                    if (character && _json[_i + 1] == '"')
                    {
                        character = false;
                        if (literal == Literal.None)
                        {
                            // c == '"': the quote is a character of the code and opens no text.
                            _out.Append(_json, _i, length);
                            _i += length - 1;
                            continue;
                        }
                    }

                    if (literal == Literal.Open && _json[_i + 1] == '"' && !verbatim && LastOfLine(_i + length, escapedToo: false))
                    {
                        // $"No {name}\"; - it was opened without a backslash and closed with one.
                        literal = Literal.None;
                        _out.Append(_json, _i, length);
                        _i += length - 1;
                        continue;
                    }

                    if (literal == Literal.Open || character) return false;
                    if (literal == Literal.Escaped && string.CompareOrdinal(_json, _i, @"\\\""", 0, 4) == 0) length = 4; // a quote inside that text
                    else if (_json[_i + 1] == '"')
                    {
                        literal = literal == Literal.None ? Literal.Escaped : Literal.None;
                        verbatim = At(_i - 1, '@') || (At(_i - 1, '$') && At(_i - 2, '@'));
                    }

                    _out.Append(_json, _i, length);
                    _i += length - 1;
                }
                else if (c == '"')
                {
                    if (literal == Literal.Open)
                    {
                        if (Ends(_i + 1, _open.Count - 1, anyName: false)) return false;
                        literal = Literal.None;
                        _out.Append("\\\"");
                    }
                    else if (Ends(_i + 1, _open.Count - 1, anyName: true))
                    {
                        _i++;
                        _out.Append('"');
                        return true;
                    }
                    else if (literal == Literal.Escaped && !verbatim && LastOfLine(_i + 1, escapedToo: true))
                    {
                        literal = Literal.None; // the other way round
                        _repaired = true;
                        _out.Append("\\\"");
                    }
                    else if (literal == Literal.Escaped || _open[_open.Count - 1] == '[')
                    {
                        return false;
                    }
                    else if (At(_i - 1, '\'') && At(_i + 1, '\''))
                    {
                        _repaired = true; // c == '"'
                        _out.Append("\\\"");
                    }
                    else if (OnlyQuotes(_i) is { } end)
                    {
                        // Contains("\""): written as in the code. Two texts cannot stand side by side in C#, so the quotes inside belong to one.
                        _repaired = true;
                        _out.Append("\\\"");
                        for (_i++; _i < end; _i += 2) _out.Append(@"\\\""");
                        _out.Append("\\\"");
                    }
                    else
                    {
                        literal = Literal.Open;
                        verbatim = At(_i - 1, '@') || (At(_i - 1, '$') && At(_i - 2, '@'));
                        _repaired = true;
                        _out.Append("\\\"");
                    }
                }
                else if (c < ' ')
                {
                    if (literal == Literal.Open) return false;
                    _out.Append(LenientJson.Escape(c));
                }
                else
                {
                    _out.Append(c);
                }
            }

            return false;
        }

        /// <summary>
        /// Where the text of code that starts at <paramref name="i"/> ends, when it holds nothing but quotes, as the code writes them: "\"" or "\"\"".
        /// Null when it is another text, or when its last quote may be the end of the argument.
        /// </summary>
        int? OnlyQuotes(int i)
        {
            if (At(i - 1, '@') || (At(i - 1, '$') && At(i - 2, '@'))) return null; // @"\"" has a backslash in it
            int end = i + 1;
            while (At(end, '\\') && At(end + 1, '"')) end += 2;
            return end > i + 1 && At(end, '"') && !Ends(end + 1, _open.Count - 1, anyName: true) ? end : null;
        }

        /// <summary>
        /// Whether no other quote stands between <paramref name="i"/> and the end of the line of code. A text of C# ends on its line, so the quote before
        /// it is the one that closes the text.
        /// </summary>
        /// <param name="escapedToo">Whether an escaped quote is one as well.</param>
        bool LastOfLine(int i, bool escapedToo)
        {
            for (; i < _json.Length && _json[i] >= ' '; i++)
            {
                if (_json[i] == '"') return Ends(i + 1, _open.Count - 1, anyName: true);
                if (_json[i] != '\\') continue;
                if (At(i + 1, 'n') || At(i + 1, 'r')) return true;
                if (escapedToo && At(i + 1, '"')) return false;
                i++;
            }

            return i < _json.Length;
        }

        /// <summary>
        /// Whether a value of the container at <paramref name="depth"/> can end before <paramref name="i"/>: what follows is its next
        /// item, or brackets that close it and what is around it. After the last one only stray brackets may follow.
        /// </summary>
        bool Ends(int i, int depth, bool anyName)
        {
            for (; ; depth--)
            {
                while (i < _json.Length && char.IsWhiteSpace(_json[i])) i++;
                if (depth < 0)
                {
                    while (i < _json.Length && (_json[i] is '}' or ']' || char.IsWhiteSpace(_json[i]))) i++;
                    return i == _json.Length;
                }

                bool inObject = _open[depth] == '{';
                if (At(i, ','))
                {
                    i++;
                    while (i < _json.Length && char.IsWhiteSpace(_json[i])) i++;
                    if (!inObject && !At(i, '{')) return depth == _open.Count - 1; // the next text or number of a list
                    return Key(inObject ? i : i + 1) is { } key && (anyName || _names.Contains(key.Name));
                }

                if (!At(i, inObject ? '}' : ']')) return false;
                i++;
            }
        }

        /// <summary>The name of a property that starts at <paramref name="i"/>, and where its value starts; null when there is none.</summary>
        (string Name, int End)? Key(int i)
        {
            while (i < _json.Length && char.IsWhiteSpace(_json[i])) i++;
            if (!At(i, '"')) return null;
            int start = ++i;
            while (i < _json.Length && (char.IsLetterOrDigit(_json[i]) || _json[i] is '_' or '-')) i++;
            if (i == start || !At(i, '"')) return null;
            var name = _json.Substring(start, i - start);
            i++;
            while (i < _json.Length && char.IsWhiteSpace(_json[i])) i++;
            return At(i, ':') ? (name, i + 1) : null;
        }

        void SkipSpace()
        {
            while (_i < _json.Length && char.IsWhiteSpace(_json[_i])) _i++;
        }

        bool At(int i, char c) => i < _json.Length && _json[i] == c;
    }
}
