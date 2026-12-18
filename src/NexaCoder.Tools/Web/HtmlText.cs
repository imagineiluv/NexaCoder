using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace NexaCoder.Tools.Web
{
    /// <summary>
    /// Turns an HTML page into Markdown-like text for the model, without a library: headings, paragraphs, lists, tables,
    /// links and code blocks stay; scripts, styles, navigation and hidden elements go. Hidden text is a common way to slip
    /// instructions to a model, as are invisible Unicode characters, so both are removed.
    /// </summary>
    public static class HtmlText
    {
        // Their content is never text for the reader.
        static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "noscript", "template", "svg", "math", "iframe", "object", "embed", "canvas", "head", "title",
            "nav", "aside", "footer", "form", "select", "button", "dialog",
        };

        // Their content is raw text: a "<" inside does not start a tag.
        static readonly HashSet<string> RawText = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "textarea", "xmp" };

        static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
        };

        static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
        {
            "p", "div", "section", "article", "main", "header", "blockquote", "figure", "figcaption", "dl", "dt", "dd",
            "ul", "ol", "table", "address", "details", "summary", "center",
        };

        static readonly Regex TitlePattern = new(@"<title[^>]*>(.*?)</title\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        static readonly Regex Attribute = new(@"([^\s=/>""']+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+)))?", RegexOptions.CultureInvariant);
        static readonly Regex Hidden = new(@"display\s*:\s*none|visibility\s*:\s*hidden", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Language = new(@"(?:^|\s)(?:language|lang)-([\w#+.-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);
        static readonly Regex BlankLines = new(@"\n{3,}", RegexOptions.CultureInvariant);
        static readonly Regex FrontMatter = new(@"\A---\n(.*?)\n---\n", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        static readonly Regex FrontTitle = new(@"^title:\s*(.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex MarkdownLink = new(@"(\]\()([^)\s]+)(\))", RegexOptions.CultureInvariant);
        static readonly Regex Scheme = new(@"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant);

        // Zero-width and direction-changing characters, and Unicode tag characters (U+E0000-E007F), which display as nothing.
        static readonly Regex Invisible = new(@"[​-‏‪-‮⁠-⁤⁦-⁩﻿­]|\uDB40[\uDC00-\uDC7F]", RegexOptions.CultureInvariant);

        /// <summary>The page's title (or "") and its text.</summary>
        public static (string Title, string Text) Convert(string html, Uri? baseUri = null)
        {
            var title = TitlePattern.Match(html) is { Success: true } m ? Clean(Whitespace.Replace(WebUtility.HtmlDecode(StripTags(m.Groups[1].Value)), " ")).Trim() : "";
            var body = MainPart(html);
            var writer = new Writer(baseUri);
            Walk(body, writer);
            return (title, writer.Finish());
        }

        /// <summary>
        /// A page served as markdown (as documentation sites do for "Accept: text/markdown"): the front matter gives the title
        /// and is dropped (it is mostly metadata), and relative links become absolute so they can be fetched.
        /// </summary>
        public static (string Title, string Text) Markdown(string markdown, Uri? baseUri = null)
        {
            var text = CleanText(markdown);
            var title = "";
            if (FrontMatter.Match(text + "\n") is { Success: true } front)
            {
                if (FrontTitle.Match(front.Groups[1].Value) is { Success: true } t) title = t.Groups[1].Value.Trim().Trim('"', '\'');
                text = text.Substring(Math.Min(text.Length, front.Length)).TrimStart('\n');
            }

            if (baseUri is not null)
            {
                text = MarkdownLink.Replace(text, m =>
                {
                    var href = m.Groups[2].Value;
                    if (href.StartsWith("#", StringComparison.Ordinal) || Scheme.IsMatch(href)) return m.Value;
                    return Uri.TryCreate(baseUri, href, out var absolute) ? m.Groups[1].Value + absolute.AbsoluteUri + m.Groups[3].Value : m.Value;
                });
            }

            return (title, text);
        }

        /// <summary>Plain text, JSON and the like: only invisible characters are removed.</summary>
        public static string CleanText(string text) => BlankLines.Replace(Clean(text.Replace("\r\n", "\n").Replace('\r', '\n')), "\n\n").Trim();

        static string Clean(string text) => Invisible.Replace(text, "");

        static string StripTags(string html) => Regex.Replace(html, "<[^>]*>", "");

        /// <summary>The &lt;main&gt; element, else the only &lt;article&gt;, else the whole page.</summary>
        static string MainPart(string html)
        {
            foreach (var tag in new[] { "main", "article" })
            {
                var open = new Regex("<" + tag + @"\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Matches(html);
                if (open.Count != 1) continue;
                int start = open[0].Index + open[0].Length;
                int end = html.LastIndexOf("</" + tag, StringComparison.OrdinalIgnoreCase);
                if (end > start) return html.Substring(start, end - start);
            }

            return html;
        }

        static void Walk(string html, Writer w)
        {
            int i = 0;
            string? skipping = null;
            int skipDepth = 0;
            while (i < html.Length)
            {
                int lt = html.IndexOf('<', i);
                if (lt < 0)
                {
                    if (skipping is null) w.Text(html.Substring(i));
                    break;
                }

                if (lt > i && skipping is null) w.Text(html.Substring(i, lt - i));
                if (string.CompareOrdinal(html, lt, "<!--", 0, 4) == 0)
                {
                    int close = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    i = close < 0 ? html.Length : close + 3;
                    continue;
                }

                int gt = TagEnd(html, lt);
                if (gt < 0)
                {
                    // A "<" that starts no tag, as in "a < b".
                    if (skipping is null) w.Text("<");
                    i = lt + 1;
                    continue;
                }

                var tagText = html.Substring(lt + 1, gt - lt - 1);
                i = gt + 1;
                if (tagText.Length == 0 || tagText[0] == '!' || tagText[0] == '?') continue;

                bool end = tagText[0] == '/';
                var name = TagName(end ? tagText.Substring(1) : tagText);
                if (name.Length == 0)
                {
                    if (skipping is null) w.Text("<" + tagText + ">");
                    continue;
                }

                bool selfClosing = !end && (tagText.EndsWith("/", StringComparison.Ordinal) || Void.Contains(name));

                if (!end && RawText.Contains(name))
                {
                    // Jump over the content: it may contain "<" that is not markup.
                    int close = html.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
                    if (skipping is null && name.Equals("textarea", StringComparison.OrdinalIgnoreCase) && close > i) w.Text(html.Substring(i, close - i));
                    i = close < 0 ? html.Length : Math.Max(i, TagEnd(html, close) + 1);
                    continue;
                }

                if (skipping is not null)
                {
                    if (!name.Equals(skipping, StringComparison.OrdinalIgnoreCase) || selfClosing) continue;
                    skipDepth += end ? -1 : 1;
                    if (skipDepth == 0) skipping = null;
                    continue;
                }

                if (!end && !selfClosing && (Dropped.Contains(name) || IsHidden(tagText)))
                {
                    skipping = name;
                    skipDepth = 1;
                    continue;
                }

                if (end) w.End(name);
                else w.Start(name, tagText, selfClosing);
            }
        }

        /// <summary>The "&gt;" that ends the tag starting at <paramref name="lt"/>, skipping quoted attribute values.</summary>
        static int TagEnd(string html, int lt)
        {
            char quote = '\0';
            for (int j = lt + 1; j < html.Length; j++)
            {
                char c = html[j];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                }
                else if (c == '"' || c == '\'')
                {
                    // Only inside a tag's attributes; a stray quote in text such as <b>don't</b> is never reached here.
                    quote = c;
                }
                else if (c == '>')
                {
                    return j;
                }
                else if (c == '<' && j > lt + 1)
                {
                    return -1;
                }
            }

            return -1;
        }

        static string TagName(string tagText)
        {
            int n = 0;
            while (n < tagText.Length && (char.IsLetterOrDigit(tagText[n]) || tagText[n] == '-' || tagText[n] == ':')) n++;
            return tagText.Substring(0, n).ToLowerInvariant();
        }

        static Dictionary<string, string> Attributes(string tagText)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int space = tagText.IndexOfAny(new[] { ' ', '\t', '\n', '\r' });
            if (space < 0) return result;
            foreach (Match m in Attribute.Matches(tagText.Substring(space)))
            {
                var value = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
                result[m.Groups[1].Value] = WebUtility.HtmlDecode(value);
            }

            return result;
        }

        static bool IsHidden(string tagText)
        {
            if (tagText.IndexOf("hidden", StringComparison.OrdinalIgnoreCase) < 0 && tagText.IndexOf("display", StringComparison.OrdinalIgnoreCase) < 0) return false;
            var attributes = Attributes(tagText);
            return attributes.ContainsKey("hidden")
                   || (attributes.TryGetValue("aria-hidden", out var aria) && aria.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
                   || (attributes.TryGetValue("style", out var style) && Hidden.IsMatch(style));
        }

        /// <summary>Builds the text: blocks are separated by blank lines, inline whitespace is collapsed outside &lt;pre&gt;.</summary>
        sealed class Writer
        {
            readonly StringBuilder _sb = new();
            readonly Uri? _base;
            readonly Stack<(bool Ordered, int Number)> _lists = new();
            readonly Stack<(int Position, string? Href)> _links = new();
            int _pre;
            int _fenceLanguage = -1;
            int _rowCells;
            bool _headerRow;
            bool _tableHasRows;

            public Writer(Uri? baseUri) => _base = baseUri;

            public void Text(string raw)
            {
                var text = Clean(WebUtility.HtmlDecode(raw));
                if (_pre > 0)
                {
                    _sb.Append(text.Replace("\r\n", "\n"));
                    return;
                }

                text = Whitespace.Replace(text, " ");
                if (text.Length == 0) return;
                if (text[0] == ' ' && (AtLineStart() || EndsWith(' '))) text = text.TrimStart();
                _sb.Append(text);
            }

            public void Start(string name, string tagText, bool selfClosing)
            {
                switch (name)
                {
                    case "br":
                        _sb.Append(_pre > 0 ? "\n" : "  \n");
                        break;
                    case "hr":
                        Block();
                        _sb.Append("---");
                        Block();
                        break;
                    case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                        Block();
                        _sb.Append('#', name[1] - '0').Append(' ');
                        break;
                    case "pre":
                        Block();
                        var lang = Attributes(tagText).TryGetValue("class", out var cls) && Language.Match(cls) is { Success: true } lm ? lm.Groups[1].Value : "";
                        _sb.Append("```");
                        _fenceLanguage = lang.Length == 0 ? _sb.Length : -1;
                        _sb.Append(lang).Append('\n');
                        _pre++;
                        break;
                    case "code":
                        if (_pre == 0) _sb.Append('`');
                        else if (_fenceLanguage >= 0 && _sb.Length == _fenceLanguage + 1 && Attributes(tagText).TryGetValue("class", out var codeClass) && Language.Match(codeClass) is { Success: true } cm)
                        {
                            // <pre><code class="language-cs">: the language is on the inner element.
                            _sb.Insert(_fenceLanguage, cm.Groups[1].Value);
                            _fenceLanguage = -1;
                        }
                        break;
                    case "strong": case "b":
                        if (_pre == 0) _sb.Append("**");
                        break;
                    case "em": case "i":
                        if (_pre == 0) _sb.Append('*');
                        break;
                    case "ul": case "ol":
                        Line();
                        _lists.Push((name == "ol", 0));
                        break;
                    case "li":
                        Line();
                        var depth = Math.Max(0, _lists.Count - 1);
                        _sb.Append(' ', depth * 2);
                        if (_lists.Count > 0 && _lists.Peek().Ordered)
                        {
                            var (ordered, number) = _lists.Pop();
                            _lists.Push((ordered, number + 1));
                            _sb.Append(number + 1).Append(". ");
                        }
                        else
                        {
                            _sb.Append("- ");
                        }

                        break;
                    case "tr":
                        Line();
                        _sb.Append('|');
                        _rowCells = 0;
                        _headerRow = false;
                        break;
                    case "td": case "th":
                        if (name == "th") _headerRow = true;
                        _sb.Append(' ');
                        break;
                    case "a":
                        var href = Attributes(tagText).TryGetValue("href", out var h) ? Absolute(h) : null;
                        _links.Push((_sb.Length, href));
                        break;
                    case "img":
                        if (Attributes(tagText).TryGetValue("alt", out var alt) && alt.Trim().Length > 0) Text("[image: " + alt.Trim() + "]");
                        break;
                    case "table":
                        Block();
                        _tableHasRows = false;
                        break;
                    default:
                        if (Blocks.Contains(name)) Block();
                        break;
                }
            }

            public void End(string name)
            {
                switch (name)
                {
                    case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                    case "p":
                        Block();
                        break;
                    case "pre":
                        if (_pre > 0) _pre--;
                        _fenceLanguage = -1;
                        if (!EndsWith('\n')) _sb.Append('\n');
                        _sb.Append("```");
                        Block();
                        break;
                    case "code":
                        if (_pre == 0) _sb.Append('`');
                        break;
                    case "strong": case "b":
                        if (_pre == 0) _sb.Append("**");
                        break;
                    case "em": case "i":
                        if (_pre == 0) _sb.Append('*');
                        break;
                    case "ul": case "ol":
                        if (_lists.Count > 0) _lists.Pop();
                        Line();
                        break;
                    case "li":
                        Line();
                        break;
                    case "td": case "th":
                        TrimEndSpaces();
                        _sb.Append(" |");
                        _rowCells++;
                        break;
                    case "tr":
                        if (_headerRow && !_tableHasRows && _rowCells > 0)
                        {
                            _sb.Append('\n').Append('|');
                            for (int c = 0; c < _rowCells; c++) _sb.Append(" --- |");
                        }

                        _tableHasRows = true;
                        Line();
                        break;
                    case "a":
                        if (_links.Count == 0) break;
                        var (position, href) = _links.Pop();
                        var text = _sb.ToString(position, _sb.Length - position).Trim();
                        if (href is not null && text.Length > 0 && !text.Equals(href, StringComparison.Ordinal))
                        {
                            _sb.Insert(position, "[");
                            _sb.Append("](").Append(href).Append(')');
                        }

                        break;
                    default:
                        if (Blocks.Contains(name)) Block();
                        break;
                }
            }

            public string Finish()
            {
                var lines = _sb.ToString().Split('\n');
                var sb = new StringBuilder();
                bool fence = false;
                foreach (var line in lines)
                {
                    if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
                    sb.Append(fence ? line : line.TrimEnd()).Append('\n');
                }

                return BlankLines.Replace(sb.ToString(), "\n\n").Trim();
            }

            string? Absolute(string href)
            {
                href = href.Trim();
                if (href.Length == 0 || href.StartsWith("#", StringComparison.Ordinal)) return null;
                if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
                // Only "scheme://" is absolute: .NET Framework would take "/docs/a" for a file path.
                if (href.IndexOf("://", StringComparison.Ordinal) > 0)
                {
                    return Uri.TryCreate(href, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https" ? absolute.AbsoluteUri : null;
                }

                return _base is not null && Uri.TryCreate(_base, href, out var resolved) && resolved.Scheme is "http" or "https" ? resolved.AbsoluteUri : null;
            }

            bool AtLineStart() => _sb.Length == 0 || _sb[_sb.Length - 1] == '\n';

            bool EndsWith(char c) => _sb.Length > 0 && _sb[_sb.Length - 1] == c;

            void TrimEndSpaces()
            {
                while (_sb.Length > 0 && _sb[_sb.Length - 1] == ' ') _sb.Length--;
            }

            void Line()
            {
                TrimEndSpaces();
                if (!AtLineStart()) _sb.Append('\n');
            }

            void Block()
            {
                if (_pre > 0) return;
                TrimEndSpaces();
                if (_sb.Length == 0) return;
                if (!AtLineStart()) _sb.Append('\n');
                if (!(_sb.Length >= 2 && _sb[_sb.Length - 2] == '\n')) _sb.Append('\n');
            }
        }
    }
}
