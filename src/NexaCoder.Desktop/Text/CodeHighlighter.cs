using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Desktop.Text
{
    public enum CodeTokenKind
    {
        Plain,
        Keyword,
        Type,
        Method,
        String,
        Number,
        Comment,
        Preprocessor,

        /// <summary>A JSON or YAML key, an XML attribute name, a PowerShell parameter.</summary>
        Property,

        /// <summary>$name in PowerShell and shell scripts, %name% in batch files.</summary>
        Variable,

        Added,
        Removed,
        Hunk,
    }

    public sealed class CodeToken
    {
        public CodeToken(CodeTokenKind kind, string text)
        {
            Kind = kind;
            Text = text;
        }

        public CodeTokenKind Kind { get; }
        public string Text { get; }

        public override string ToString() => $"{Kind}:{Text}";
    }

    /// <summary>
    /// Colors the code blocks of answers by the language after the fence (```csharp). C# goes through Roslyn's parser,
    /// the one the tools use; XML (csproj, XAML), JSON, YAML, PowerShell, shell, batch, SQL, Python, diffs and the C family
    /// (JavaScript, TypeScript, Java, C++, Go...) through a small lexer each. A block without a language, or with one not
    /// listed here, stays plain. The tokens' text together is always the code as given, so a block that is still
    /// streaming in, or does not parse, loses nothing.
    /// </summary>
    public static class CodeHighlighter
    {
        enum Language
        {
            None,
            CSharp,
            Xml,
            Json,
            Yaml,
            PowerShell,
            Shell,
            Batch,
            Sql,
            Python,
            CFamily,
            Diff,
        }

        static readonly Dictionary<string, Language> Names = Build(
            (Language.CSharp, "csharp c# cs csx cake"),
            (Language.Xml, "xml xaml axaml csproj vbproj fsproj proj props targets config resx nuspec html htm xhtml svg wxs xsd xsl xslt"),
            (Language.Json, "json jsonc json5"),
            (Language.Yaml, "yaml yml"),
            (Language.PowerShell, "powershell ps ps1 psm1 psd1 pwsh posh"),
            (Language.Shell, "bash sh shell zsh console shellscript"),
            (Language.Batch, "bat batch cmd dos"),
            (Language.Sql, "sql tsql t-sql mssql mysql postgres postgresql pgsql plsql sqlite"),
            (Language.Python, "python py python3"),
            (Language.CFamily, "js javascript jsx mjs cjs ts typescript tsx java kotlin kt c h cpp c++ cc cxx hpp hxx go golang rust rs swift php dart scala groovy gradle"),
            (Language.Diff, "diff patch udiff"));

        static Dictionary<string, Language> Build(params (Language Language, string Names)[] table)
        {
            var names = new Dictionary<string, Language>(StringComparer.OrdinalIgnoreCase);
            foreach (var (language, list) in table)
            {
                foreach (var name in list.Split(' ')) names[name] = language;
            }

            return names;
        }

        /// <summary>The language word of a fence's info string ("csharp title=x" → "csharp"), as written; "" when there is none.</summary>
        public static string Label(string? info)
        {
            var word = (info ?? "").Trim();
            int end = 0;
            while (end < word.Length && !char.IsWhiteSpace(word[end]) && word[end] != '{' && word[end] != ',') end++;
            return word.Substring(0, end).TrimStart('.');
        }

        /// <summary>Whether <paramref name="info"/> names a language that gets colors.</summary>
        public static bool Knows(string? info) => Names.ContainsKey(Label(info));

        public static IReadOnlyList<CodeToken> Highlight(string? info, string code)
        {
            code ??= "";
            Names.TryGetValue(Label(info), out var language);
            try
            {
                return language switch
                {
                    Language.CSharp => FromSpans(code, CSharpColorizer.Classify(code)),
                    Language.Xml => Xml(code),
                    Language.Diff => Diff(code),
                    Language.None => Plain(code),
                    _ => new Lexer(RulesOf(language), code).Run(),
                };
            }
            catch (Exception)
            {
                // Coloring is decoration: whatever goes wrong, the code is still shown.
                return Plain(code);
            }
        }

        static IReadOnlyList<CodeToken> Plain(string code) =>
            code.Length == 0 ? Array.Empty<CodeToken>() : new[] { new CodeToken(CodeTokenKind.Plain, code) };

        // ---- C# -----------------------------------------------------------------------------

        static IReadOnlyList<CodeToken> FromSpans(string code, IReadOnlyList<ClassifiedSpan> spans)
        {
            var tokens = new List<CodeToken>();
            int at = 0;
            foreach (var span in spans)
            {
                if (span.Start < at || span.Start + span.Length > code.Length) continue;
                if (span.Start > at) tokens.Add(new CodeToken(CodeTokenKind.Plain, code.Substring(at, span.Start - at)));
                tokens.Add(new CodeToken(KindOf(span.Kind), code.Substring(span.Start, span.Length)));
                at = span.Start + span.Length;
            }

            if (at < code.Length) tokens.Add(new CodeToken(CodeTokenKind.Plain, code.Substring(at)));
            return tokens;
        }

        static CodeTokenKind KindOf(CSharpClass kind) => kind switch
        {
            CSharpClass.Keyword => CodeTokenKind.Keyword,
            CSharpClass.Type => CodeTokenKind.Type,
            CSharpClass.Method => CodeTokenKind.Method,
            CSharpClass.String => CodeTokenKind.String,
            CSharpClass.Number => CodeTokenKind.Number,
            CSharpClass.Comment => CodeTokenKind.Comment,
            CSharpClass.Preprocessor => CodeTokenKind.Preprocessor,
            _ => CodeTokenKind.Plain,
        };

        // ---- diff ---------------------------------------------------------------------------

        static IReadOnlyList<CodeToken> Diff(string code)
        {
            var tokens = new List<CodeToken>();
            var lines = code.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var kind = line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) ||
                           line.StartsWith("diff ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal)
                    ? CodeTokenKind.Comment
                    : line.StartsWith("@@", StringComparison.Ordinal) ? CodeTokenKind.Hunk
                    : line.StartsWith("+", StringComparison.Ordinal) ? CodeTokenKind.Added
                    : line.StartsWith("-", StringComparison.Ordinal) ? CodeTokenKind.Removed
                    : CodeTokenKind.Plain;
                var text = i < lines.Length - 1 ? line + "\n" : line;
                if (text.Length > 0) tokens.Add(new CodeToken(kind, text));
            }

            return tokens;
        }

        // ---- XML ----------------------------------------------------------------------------

        static IReadOnlyList<CodeToken> Xml(string code)
        {
            var output = new Output(code);
            int i = 0, n = code.Length;
            while (i < n)
            {
                if (At(code, i, "<!--"))
                {
                    i = output.Emit(CodeTokenKind.Comment, i, EndOf(code, i + 4, "-->"));
                }
                else if (At(code, i, "<![CDATA["))
                {
                    i = output.Emit(CodeTokenKind.String, i, EndOf(code, i + 9, "]]>"));
                }
                else if (At(code, i, "<?") || At(code, i, "<!"))
                {
                    i = output.Emit(CodeTokenKind.Preprocessor, i, EndOf(code, i + 2, ">"));
                }
                else if (code[i] == '<' && i + 1 < n && (IsNameStart(code[i + 1]) || code[i + 1] == '/'))
                {
                    i = XmlTag(code, i, output);
                }
                else
                {
                    output.Plain(code[i]);
                    i++;
                }
            }

            return output.Done();
        }

        /// <summary>A tag from its '&lt;': the name, then attributes and their quoted values, up to '&gt;'.</summary>
        static int XmlTag(string code, int i, Output output)
        {
            int n = code.Length;
            output.Plain(code[i++]);
            if (i < n && code[i] == '/') output.Plain(code[i++]);
            int start = i;
            while (i < n && IsXmlName(code[i])) i++;
            output.Emit(CodeTokenKind.Keyword, start, i);

            while (i < n && code[i] != '>' && code[i] != '<')
            {
                char c = code[i];
                if (c == '"' || c == '\'')
                {
                    int close = code.IndexOf(c, i + 1);
                    i = output.Emit(CodeTokenKind.String, i, close < 0 ? n : close + 1);
                }
                else if (IsNameStart(c))
                {
                    start = i;
                    while (i < n && IsXmlName(code[i])) i++;
                    output.Emit(CodeTokenKind.Property, start, i);
                }
                else
                {
                    output.Plain(c);
                    i++;
                }
            }

            if (i < n && code[i] == '>') output.Plain(code[i++]);
            return i;
        }

        static bool IsNameStart(char c) => char.IsLetter(c) || c == '_';
        static bool IsXmlName(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ':';

        // ---- the other languages: one lexer, rules per language ------------------------------

        sealed class Rules
        {
            public string[] LineComments = Array.Empty<string>();

            /// <summary>Line comments that count only at the start of a line or after a space ('#' in shell: not in $#).</summary>
            public bool CommentsAfterSpace;

            public (string Open, string Close)[] BlockComments = Array.Empty<(string, string)>();
            public string Quotes = "\"'";

            /// <summary>The escape character inside strings, or '\0'.</summary>
            public char Escape = '\\';

            /// <summary>Two quotes inside a string stand for one ('' in SQL and PowerShell).</summary>
            public bool DoubledQuotes;

            public bool MultilineStrings;
            public bool TripleQuotes;
            public HashSet<string> Keywords = new();
            public bool CallsAreMethods = true;
            public bool DollarVariables;
            public bool PercentVariables;

            /// <summary>PowerShell: -Name is a parameter (or an operator such as -eq), Verb-Noun is a command.</summary>
            public bool PowerShellWords;

            /// <summary>JSON and YAML: a string or word before ':' is a key.</summary>
            public bool Keys;

            /// <summary>Words of letters, digits, '-' and '.' (YAML keys such as build-tool.name).</summary>
            public bool DottedWords;
        }

        static HashSet<string> Words(string words, bool ignoreCase = false) =>
            new(words.Split(new[] { ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries), ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        static readonly HashSet<string> PowerShellOperators = Words(
            "eq ne gt ge lt le like notlike match notmatch contains notcontains in notin replace split join and or xor not band bor " +
            "is isnot as f ceq cne clike cmatch ieq ine ilike imatch", ignoreCase: true);

        static readonly Dictionary<Language, Rules> AllRules = new()
        {
            [Language.Json] = new Rules
            {
                LineComments = new[] { "//" },
                BlockComments = new[] { ("/*", "*/") },
                Quotes = "\"",
                Keywords = Words("true false null"),
                CallsAreMethods = false,
                Keys = true,
            },
            [Language.Yaml] = new Rules
            {
                LineComments = new[] { "#" },
                CommentsAfterSpace = true,
                Escape = '\0',
                DoubledQuotes = true,
                Keywords = Words("true false null yes no on off", ignoreCase: true),
                CallsAreMethods = false,
                Keys = true,
                DottedWords = true,
            },
            [Language.PowerShell] = new Rules
            {
                LineComments = new[] { "#" },
                CommentsAfterSpace = true,
                BlockComments = new[] { ("<#", "#>") },
                Escape = '`',
                DoubledQuotes = true,
                MultilineStrings = true,
                Keywords = Words(
                    "begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach " +
                    "function hidden if in param process return static switch throw trap try until using while workflow", ignoreCase: true),
                CallsAreMethods = false,
                DollarVariables = true,
                PowerShellWords = true,
            },
            [Language.Shell] = new Rules
            {
                LineComments = new[] { "#" },
                CommentsAfterSpace = true,
                MultilineStrings = true,
                Keywords = Words("if then else elif fi for while until do done case esac in function return exit export local readonly declare unset shift break continue source alias"),
                CallsAreMethods = false,
                DollarVariables = true,
            },
            [Language.Batch] = new Rules
            {
                LineComments = new[] { "rem ", "::" },
                CommentsAfterSpace = true,
                Quotes = "\"",
                Escape = '\0',
                Keywords = Words("if else for in do goto call exit set setlocal endlocal echo not exist defined errorlevel shift pause equ neq lss leq gtr geq", ignoreCase: true),
                CallsAreMethods = false,
                PercentVariables = true,
            },
            [Language.Sql] = new Rules
            {
                LineComments = new[] { "--" },
                BlockComments = new[] { ("/*", "*/") },
                Quotes = "'",
                Escape = '\0',
                DoubledQuotes = true,
                MultilineStrings = true,
                Keywords = Words(
                    "select from where and or not insert into values update set delete create alter drop table view index procedure " +
                    "function trigger as on join inner left right outer full cross apply group by order having distinct top limit offset " +
                    "fetch next rows only union all except intersect exists in is null like between case when then else end begin commit " +
                    "rollback transaction tran declare primary key foreign references default constraint unique check if go exec execute " +
                    "return with nolock asc desc int bigint smallint tinyint varchar nvarchar char nchar bit datetime datetime2 date time " +
                    "decimal numeric float real money text uniqueidentifier identity output inserted deleted merge using matched true false",
                    ignoreCase: true),
                CallsAreMethods = true,
            },
            [Language.Python] = new Rules
            {
                LineComments = new[] { "#" },
                TripleQuotes = true,
                Keywords = Words(
                    "and as assert async await break class continue def del elif else except False finally for from global if import " +
                    "in is lambda None nonlocal not or pass raise return True try while with yield self"),
            },
            [Language.CFamily] = new Rules
            {
                LineComments = new[] { "//" },
                BlockComments = new[] { ("/*", "*/") },
                Quotes = "\"'`",
                Keywords = Words(
                    "abstract as async await auto bool boolean break case catch char class const constexpr continue crate default defer " +
                    "delete do double else enum explicit export extends extern false final finally float fn for from fun func function go " +
                    "goto if impl implements import in inline instanceof int interface internal is let long loop mod mut namespace new nil " +
                    "null object of override package private protected pub public readonly return self short signed sizeof static string " +
                    "struct super switch template this throw throws trait true try type typedef typename typeof undefined union unsafe " +
                    "unsigned use using val var virtual void volatile when where while yield"),
            },
        };

        static Rules RulesOf(Language language) => AllRules[language];

        /// <summary>Collects tokens, joining neighbors of the same kind.</summary>
        sealed class Output
        {
            readonly string _code;
            readonly List<CodeToken> _tokens = new();
            readonly StringBuilder _plain = new();

            public Output(string code) => _code = code;

            public void Plain(char c) => _plain.Append(c);

            /// <summary>Adds code[start..end) as <paramref name="kind"/> and returns end.</summary>
            public int Emit(CodeTokenKind kind, int start, int end)
            {
                if (end <= start) return start;
                if (kind == CodeTokenKind.Plain)
                {
                    _plain.Append(_code, start, end - start);
                    return end;
                }

                FlushPlain();
                _tokens.Add(new CodeToken(kind, _code.Substring(start, end - start)));
                return end;
            }

            void FlushPlain()
            {
                if (_plain.Length == 0) return;
                _tokens.Add(new CodeToken(CodeTokenKind.Plain, _plain.ToString()));
                _plain.Clear();
            }

            public IReadOnlyList<CodeToken> Done()
            {
                FlushPlain();
                return _tokens;
            }
        }

        sealed class Lexer
        {
            readonly Rules _rules;
            readonly string _code;
            readonly Output _output;

            public Lexer(Rules rules, string code)
            {
                _rules = rules;
                _code = code;
                _output = new Output(code);
            }

            public IReadOnlyList<CodeToken> Run()
            {
                int i = 0, n = _code.Length;
                while (i < n)
                {
                    int next = Comment(i);
                    if (next < 0) next = Text(i);
                    if (next < 0) next = Variable(i);
                    if (next < 0) next = NumberAt(i);
                    if (next < 0) next = Word(i);
                    if (next < 0)
                    {
                        _output.Plain(_code[i]);
                        next = i + 1;
                    }

                    i = next;
                }

                return _output.Done();
            }

            bool LineStartOrSpaceBefore(int i)
            {
                int j = i - 1;
                return j < 0 || char.IsWhiteSpace(_code[j]);
            }

            int Comment(int i)
            {
                foreach (var (open, close) in _rules.BlockComments)
                {
                    if (At(_code, i, open)) return _output.Emit(CodeTokenKind.Comment, i, EndOf(_code, i + open.Length, close));
                }

                foreach (var marker in _rules.LineComments)
                {
                    if (!AtIgnoreCase(_code, i, marker)) continue;
                    if (_rules.CommentsAfterSpace && !LineStartOrSpaceBefore(i)) continue;
                    int end = _code.IndexOf('\n', i);
                    return _output.Emit(CodeTokenKind.Comment, i, end < 0 ? _code.Length : end);
                }

                return -1;
            }

            int Text(int i)
            {
                char quote = _code[i];
                if (_rules.Quotes.IndexOf(quote) < 0) return -1;

                // A ' after a letter is an apostrophe (don't), not a string; but Python's f'..', r'..' and b'..' are strings.
                if (quote == '\'' && _rules.Quotes.Length > 1 && i > 0 && char.IsLetterOrDigit(_code[i - 1]) && !IsStringPrefix(i - 1)) return -1;

                if (_rules.TripleQuotes && At(_code, i, new string(quote, 3)))
                {
                    return Finish(i, EndOf(_code, i + 3, new string(quote, 3)));
                }

                // PowerShell's ` escapes only inside "..."; its '...' takes no escapes.
                bool escapes = _rules.Escape != '\0' && !(_rules.Escape == '`' && quote == '\'');
                int n = _code.Length, j = i + 1;
                while (j < n)
                {
                    char c = _code[j];
                    if (escapes && c == _rules.Escape)
                    {
                        j += 2;
                        continue;
                    }

                    if (c == quote)
                    {
                        if (_rules.DoubledQuotes && j + 1 < n && _code[j + 1] == quote)
                        {
                            j += 2;
                            continue;
                        }

                        j++;
                        break;
                    }

                    if (c == '\n' && !_rules.MultilineStrings && quote != '`') break;
                    j++;
                }

                return Finish(i, Math.Min(j, n));
            }

            /// <summary>Python: the letter before a quote starts the string (f, r, b, u), unless it ends a longer word.</summary>
            bool IsStringPrefix(int i) =>
                _rules.TripleQuotes && "fFrRbBuU".IndexOf(_code[i]) >= 0 && (i == 0 || !char.IsLetterOrDigit(_code[i - 1]));

            /// <summary>A string just read: a key when ':' follows (JSON, YAML), else a string.</summary>
            int Finish(int start, int end) =>
                _output.Emit(_rules.Keys && ColonAfter(end) ? CodeTokenKind.Property : CodeTokenKind.String, start, end);

            bool ColonAfter(int i)
            {
                while (i < _code.Length && (_code[i] == ' ' || _code[i] == '\t')) i++;
                return i < _code.Length && _code[i] == ':';
            }

            int Variable(int i)
            {
                int n = _code.Length;
                char c = _code[i];
                if (_rules.DollarVariables && c == '$' && i + 1 < n)
                {
                    char d = _code[i + 1];
                    if (d == '{')
                    {
                        int close = _code.IndexOf('}', i + 2);
                        if (close > 0 && _code.IndexOf('\n', i, close - i) < 0) return _output.Emit(CodeTokenKind.Variable, i, close + 1);
                    }

                    if (char.IsLetterOrDigit(d) || d is '_' or '?' or '#' or '@' or '*' or '$')
                    {
                        int j = i + 2;
                        if (char.IsLetter(d) || d == '_')
                        {
                            while (j < n && (char.IsLetterOrDigit(_code[j]) || _code[j] == '_' || (_code[j] == ':' && j + 1 < n && char.IsLetter(_code[j + 1])))) j++;
                        }

                        return _output.Emit(CodeTokenKind.Variable, i, j);
                    }
                }

                if (_rules.PercentVariables && c == '%' && i + 1 < n)
                {
                    char d = _code[i + 1];
                    if (char.IsDigit(d) || d == '*') return _output.Emit(CodeTokenKind.Variable, i, i + 2);
                    if (d == '~')
                    {
                        // %~dp0: modifier letters, then the argument's digit.
                        int j = i + 2;
                        while (j < n && char.IsLetter(_code[j])) j++;
                        if (j < n && char.IsDigit(_code[j])) j++;
                        return _output.Emit(CodeTokenKind.Variable, i, j);
                    }

                    int close = _code.IndexOf('%', i + 1);
                    if (close > i + 1 && _code.Substring(i + 1, close - i - 1).All(ch => char.IsLetterOrDigit(ch) || ch is '_' or ':' or '~' or '=' or ',' or '-'))
                    {
                        return _output.Emit(CodeTokenKind.Variable, i, close + 1);
                    }
                }

                if (_rules.PowerShellWords && c == '-' && i + 1 < n && char.IsLetter(_code[i + 1]) && LineStartOrSpaceBefore(i))
                {
                    int j = i + 1;
                    while (j < n && (char.IsLetterOrDigit(_code[j]) || _code[j] == '_')) j++;
                    var word = _code.Substring(i + 1, j - i - 1);
                    return _output.Emit(PowerShellOperators.Contains(word) ? CodeTokenKind.Keyword : CodeTokenKind.Property, i, j);
                }

                return -1;
            }

            int NumberAt(int i)
            {
                char c = _code[i];
                if (!char.IsDigit(c)) return -1;
                if (i > 0 && (char.IsLetter(_code[i - 1]) || _code[i - 1] == '_')) return -1;
                int j = i + 1, n = _code.Length;
                while (j < n && (char.IsLetterOrDigit(_code[j]) || _code[j] == '_' || (_code[j] == '.' && j + 1 < n && char.IsDigit(_code[j + 1])))) j++;
                return _output.Emit(CodeTokenKind.Number, i, j);
            }

            int Word(int i)
            {
                if (!IsNameStart(_code[i])) return -1;
                if (i > 0 && (char.IsLetterOrDigit(_code[i - 1]) || _code[i - 1] == '_')) return -1;
                int n = _code.Length, j = i + 1;
                while (j < n && (char.IsLetterOrDigit(_code[j]) || _code[j] == '_' ||
                                 (_rules.DottedWords && (_code[j] == '-' || _code[j] == '.') && j + 1 < n && char.IsLetterOrDigit(_code[j + 1])))) j++;

                // PowerShell commands: Verb-Noun (Get-ChildItem, Invoke-WebRequest).
                if (_rules.PowerShellWords && j + 1 < n && _code[j] == '-' && char.IsUpper(_code[j + 1]) && char.IsUpper(_code[i]))
                {
                    int k = j + 1;
                    while (k < n && (char.IsLetterOrDigit(_code[k]) || _code[k] == '_')) k++;
                    return _output.Emit(CodeTokenKind.Method, i, k);
                }

                var word = _code.Substring(i, j - i);
                var kind = _rules.Keys && ColonAfter(j) && LineHasOnlySpaceOrDashBefore(i) ? CodeTokenKind.Property
                    : _rules.Keywords.Contains(word) ? CodeTokenKind.Keyword
                    : _rules.CallsAreMethods && ParenAfter(j) ? CodeTokenKind.Method
                    : CodeTokenKind.Plain;
                return _output.Emit(kind, i, j);
            }

            /// <summary>YAML keys start their line (after indentation, or "- " in a list).</summary>
            bool LineHasOnlySpaceOrDashBefore(int i)
            {
                for (int j = i - 1; j >= 0 && _code[j] != '\n'; j--)
                {
                    if (_code[j] != ' ' && _code[j] != '\t' && _code[j] != '-') return false;
                }

                return true;
            }

            bool ParenAfter(int i) => i < _code.Length && _code[i] == '(';
        }

        static bool At(string code, int i, string text) => string.CompareOrdinal(code, i, text, 0, text.Length) == 0;

        static bool AtIgnoreCase(string code, int i, string text) =>
            i + text.Length <= code.Length && string.Compare(code, i, text, 0, text.Length, StringComparison.OrdinalIgnoreCase) == 0;

        /// <summary>The index just after <paramref name="close"/> found from <paramref name="from"/>, or the end of the text.</summary>
        static int EndOf(string code, int from, string close)
        {
            int at = from <= code.Length ? code.IndexOf(close, from, StringComparison.Ordinal) : -1;
            return at < 0 ? code.Length : at + close.Length;
        }
    }
}
