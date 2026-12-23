using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Looks up what an answer says is missing ("ShopB has no OrderValidator", a "없음" in a table that compares projects, a list
    /// of what is "only in ShopA"). What is there after all goes back to the model once, with its place. The index decides, not
    /// the model; a sentence that is not clearly about a type, member or file is left alone.
    /// </summary>
    public sealed class MissingClaims
    {
        const int MaxShown = 8;
        const int MaxLineLength = 2000; // longer ones are data, not sentences
        const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
        static readonly TimeSpan MatchLimit = TimeSpan.FromSeconds(1);

        // One name is taken whole or not at all (?>...): "ShopA" is not "Shop" and "A", and a long list does not take forever.
        const string OneName = @"(?>(?:[A-Za-z0-9_.\-]+[/\\])*[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*(?:<[A-Za-z0-9_, ]{1,40}>)?)";
        const string Names = @"(?<![A-Za-z0-9_./\\@\-])(?<n>" + OneName + @")(?:\s*(?:,|·|&|와|과|및|이나|랑|그리고|\band\b|\bor\b)\s*(?<n>" + OneName + ")){0,30}";
        const string Kinds = @"(?:\s*(?:클래스|타입|형식|인터페이스|구조체|열거형|레코드|메서드|메소드|함수|속성|프로퍼티|필드|파일|정의|선언|\b(?:class|type|interface|struct|enum|record|method|property|field|file)(?:e?s)?\b)들?)*";
        const string Aside = @"(?:\s*\([^()\n]{0,80}\))?";

        // "ShopB에는", "ShopB 프로젝트에서", "ShopA와 ShopB에"
        const string Token = @"(?<p>[^\s,()]{1,80}?)";
        const string KoreanPlace = @"(?:\S{1,80}(?:와|과|,)\s+)?" + Token + @"(?:\s*(?:프로젝트|폴더|솔루션|네임스페이스|쪽))?(?:에서는|에서도|에서|에는|에도|에|엔)";
        const string KoreanMissing = @"(?:없(?:습니다|음|다|어요|네요|고|으며|지만|는데|는 것)|(?:존재하지|발견되지|확인되지|검색되지|보이지) ?않(?!으면|을|는 경우|는지)|찾지 ?못|찾을 ?수(?:가|는)? ?없|발견하지 ?못|못 ?찾|누락(?!된|시|하))";

        const string EnglishToken = @"(?<p>(?<![A-Za-z0-9_./\\\-])[A-Za-z0-9_./\\\-]{0,80}[A-Za-z0-9_])";
        const string EnglishPlace = @"(?:\s+(?:anywhere\s+)?(?:in|from)\s+(?:the\s+)?" + EnglishToken + @"(?:\s+(?:project|folder|repository|solution|codebase))?)?";
        const string EnglishEnd = @"(?=\s*(?:[.,;:)]|$|anywhere\b|but\b|and\b|while\b))";
        const string Named = @"(?:(?:an?|any|the)\s+)?(?:(?:class|type|interface|struct|enum|record|method|property|field|file)(?:e?s)?\s+)?(?:(?:named|called)\s+)?";

        static readonly Regex[] Missing =
        {
            new(Names + Aside + @"(?:\s*이?라는)?" + Kinds + Aside + @"(?:은|는|이|가|도|을|를|의 경우)?(?:\s*[:=→–—\-]\s*)?" +
                @"(?:\s+\S{1,80}(?:에서는|에서|에는|에|엔)\s+(?:있|존재하)\S{0,20})?(?:\s*" + KoreanPlace + @")?(?:\s+(?:전혀|아예|현재|아직|따로|별도로|실제로))*\s*" + KoreanMissing, Options, MatchLimit),
            new(Names + Kinds + @"\s*:?\s+(?:(?:(?:is|are|was|were|does|do|did|could|can)(?:\s+not|n't)|cannot)\s+(?:be\s+)?(?:found|exist|present|defined)|(?:is\s+|are\s+)?(?:not found|missing))\b" + EnglishPlace + EnglishEnd, Options, MatchLimit),
            new(@"\b(?:(?:could|can|did)(?:\s+not|n't)|cannot|unable to)\s+(?:find|locate)\s+" + Named + Names + Kinds + EnglishPlace + EnglishEnd, Options, MatchLimit),
            new(@"\bthere(?:\s+is|\s+are|'s)\s+no\s+" + Named + Names + Kinds + EnglishPlace + EnglishEnd, Options, MatchLimit),
            new(EnglishToken + @"(?:\s+(?:project|folder))?\s+(?:has no|lacks|(?:does not|doesn't)\s+(?:have|contain|define|include))\s+" + Named + Names + Kinds + EnglishEnd, Options, MatchLimit),
        };

        const string OnlyKorean = @"(?<![^\s,()])" + Token + @"(?:\s*(?:프로젝트|폴더|솔루션|쪽))?에만\s*(?:있|존재|정의|포함)";
        const string OnlyEnglish = @"\b(?:only\s+(?:exists?\s+|present\s+|found\s+|defined\s+)?in|unique\s+to)\s+(?:the\s+)?" + EnglishToken;
        static readonly Regex Only = new("(?:" + OnlyKorean + "|" + OnlyEnglish + ")", Options, MatchLimit);
        static readonly Regex NameOnly = new(Names + Kinds + Aside + @"(?:은|는|이|가|\s+(?:is|are|exists?))?\s*(?:" + OnlyKorean + "|" + OnlyEnglish + ")", Options, MatchLimit);

        static readonly Regex Conditional = new(@"\b(?:if|when|unless|whether)\b|만약", Options, MatchLimit);
        static readonly Regex PlaceBefore = new(@"(?<![^\s,()])" + Token + @"(?:\s*(?:프로젝트|폴더|솔루션|네임스페이스|쪽))?(?:에서는|에서|에는|에|엔)(?=\s)(?!\s+(?:있는|나온|적힌|언급))", Options, MatchLimit);
        static readonly Regex Bullet = new(@"^(?<indent>\s*)(?:[-+•]|\d+[.)])\s+(?<text>.*)$", Options, MatchLimit);
        static readonly Regex Leading = new("^" + Names + Kinds + @"\s*(?:$|[:(,→–—\-])", Options, MatchLimit);
        static readonly Regex Asides = new(@"\s*\([^()\n]*\)", Options, MatchLimit);
        static readonly Regex OnlyNames = new("^" + Names + Kinds + @"\s*$", Options, MatchLimit);
        static readonly Regex NoCell = new(@"^(?:없음|없다|없습니다|미존재|존재하지 않음|누락|미구현|[xX✗✘❌✕✖×]|[-–—]|no|none|missing|not found|absent|n/a)\s*(?:\(.*\))?$", Options, MatchLimit);
        static readonly Regex Separator = new(@"^\|?\s*:?-{2,}", Options, MatchLimit);
        static readonly Regex Link = new(@"\[([^\]\n]+)\]\([^)\n]*\)", Options, MatchLimit);
        static readonly Regex Sentence = new(@"(?<=[.!?])\s+", Options, MatchLimit);
        static readonly Regex Compound = new(@"^_\w|[a-z0-9][A-Z]|^[A-Z]{2,}[a-z]", RegexOptions.CultureInvariant);

        static readonly HashSet<string> Everywhere = new(StringComparer.OrdinalIgnoreCase)
        {
            "어디", "양쪽", "양측", "두", "모두", "전체", "코드베이스", "코드", "저장소", "리포지토리", "솔루션", "프로젝트", "결과", "검색",
            "codebase", "code", "repository", "repo", "solution", "project", "either", "both",
        };

        static readonly HashSet<string> Opened = new(StringComparer.OrdinalIgnoreCase) { "이", "현재", "연", "열린", "this", "current", "opened" };

        readonly ToolContext _context;
        readonly SymbolIndex _index;

        /// <summary>Folders outside the opened one that the requests so far were about: "look again" does not repeat them.</summary>
        readonly List<string> _outside = new();

        public MissingClaims(ToolContext context, SymbolIndex index)
        {
            _context = context;
            _index = index;
        }

        /// <summary>Longer than this and the answer goes out unchecked.</summary>
        public TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>One statement of an answer: a name that is missing in a place (null: anywhere), or that is only there.</summary>
        internal sealed record Claim(string Name, string? Place, bool OnlyThere = false);

        /// <summary>What is wrong in the answer, or null. Files in <paramref name="changed"/> do not count: the answer tells what was missing before.</summary>
        public async Task<AnswerProblem?> CheckAsync(string request, string answer, IReadOnlyCollection<string> changed, CancellationToken cancellationToken)
        {
            if (_context.Permissions.Evaluate("read", ".") != PermissionEffect.Allow) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await Task.Run(() => Check(request, answer, changed, limit.Token), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException or RegexMatchTimeoutException)
            {
                return null; // a help only
            }
        }

        AnswerProblem? Check(string request, string answer, IReadOnlyCollection<string> changed, CancellationToken cancellationToken)
        {
            var root = _context.Root;
            var inside = new Lazy<List<string>>(() => _context.Walker.EnumerateFiles(root).Take(50_000).ToList());
            foreach (var (folder, _) in RequestFolders.Find(request, root, () => inside.Value, cancellationToken))
            {
                if (RequestFolders.MayRead(_context, folder) && !_outside.Contains(folder, PathUtil.Comparer)) _outside.Add(folder);
            }

            var claims = Extract(answer);
            if (claims.Count == 0) return null;

            var files = inside.Value.Concat(_outside.SelectMany(f => _context.Walker.EnumerateFiles(f).Take(20_000))).Distinct(PathUtil.Comparer).ToList();
            _index.Refresh(files.Where(SyntaxChecker.IsCSharp).ToList(), _context.Limits.MaxFileBytes, cancellationToken);
            var places = new Places(root, _outside, files);
            var lines = new List<string>();
            var names = new List<string>();
            foreach (var claim in claims)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? folder = null;
                if (claim.OnlyThere)
                {
                    folder = places.Other(claim.Place!, request, answer);
                    if (folder is null) continue;
                }
                else if (claim.Place is { } place && !Everywhere.Contains(place))
                {
                    folder = Opened.Contains(place) ? root : places.Find(place);
                    if (folder is null) continue; // "not in the tests": not a place that can be looked up
                }

                var where = folder is null ? files : places.FilesOf(folder);
                var found = Look(claim.Name, where, anyMember: folder is null).Where(h => !changed.Contains(h.File, PathUtil.Comparer)).ToList();
                if (found.Count == 0 || (folder is null && SaysWhere(answer, claim.Name, found.Select(h => h.File), places))) continue;
                if (names.Contains(claim.Name + folder)) continue;
                names.Add(claim.Name + folder);
                lines.Add($"- {claim.Name}{(folder is null ? "" : $" is in {places.NameOf(folder)}")}: " + string.Join("; ", found.Take(2).Select(h => h.Text)) + (found.Count > 2 ? $"; and {found.Count - 2} more" : ""));
            }

            if (lines.Count == 0) return null;
            var shown = string.Join("\n", lines.Take(MaxShown)) + (lines.Count > MaxShown ? $"\n- ... and {lines.Count - MaxShown} more" : "");
            return new AnswerProblem(
                "NexaCoder checked your answer. It says that these are missing, but they are there:\n" + shown +
                "\nRead them, correct what your answer says about them, and give the whole answer again. Do not write about this check.",
                "The answer says that something is missing, but it is there; asking the model to look again (agent.checkMissing):\n" + shown);
        }

        List<(string File, string Text)> Look(string name, IReadOnlyList<string> files, bool anyMember)
        {
            if (IsFile(name))
            {
                var wanted = "/" + PathUtil.ToSlash(name).TrimStart('.', '/');
                return files.Where(f => PathUtil.ToSlash(f).EndsWith(wanted, StringComparison.OrdinalIgnoreCase)).Select(f => (f, _context.Display(f))).ToList();
            }

            // A member without its type counts only when nothing of that name should be there: each class may have a "Total".
            bool member = name.Contains('.') || (anyMember && Compound.IsMatch(name));
            var hits = _index.Search(files, name, member ? null : "type", int.MaxValue).Where(h => h.Score == 100).ToList();
            if (hits.Any(h => h.Entry.IsType)) hits.RemoveAll(h => !h.Entry.IsType);
            return hits.Select(h => (h.File, $"{_context.Display(h.File)}:{h.Entry.Line} {(h.Entry.Signature.Length > 120 ? h.Entry.Kind + " " + h.Entry.Name : h.Entry.Signature)}")).ToList();
        }

        static bool IsFile(string name) => name.IndexOfAny(new[] { '/', '\\' }) >= 0 || RequestLocator.IsSourceFile(name);

        /// <summary>Another sentence of the answer tells where the name is: "not in the opened folder" was meant.</summary>
        static bool SaysWhere(string answer, string name, IEnumerable<string> found, Places places)
        {
            var known = found.SelectMany(f => new[] { Path.GetFileName(f), places.NameOf(places.Of(f)) }).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return Sentences(answer).Where(s => !Missing.Any(m => m.IsMatch(s)))
                .Any(s => HasWord(s, name) && known.Any(k => HasWord(s, k)));
        }

        static bool HasWord(string text, string word) => Regex.IsMatch(text, @"(?<![A-Za-z0-9_])" + Regex.Escape(word) + @"(?![A-Za-z0-9_])", Options, MatchLimit);

        /// <summary>The lines of the answer without code blocks and Markdown signs.</summary>
        static List<string> Lines(string answer)
        {
            var lines = new List<string>();
            bool code = false;
            foreach (var raw in answer.Replace("\r", "").Split('\n'))
            {
                if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code = !code;
                    continue;
                }

                if (code || raw.Length > MaxLineLength) continue;
                var line = Regex.Replace(raw, @"^(\s*)\*\s+", "$1- ");
                lines.Add(Link.Replace(line, "$1").Replace("**", "").Replace("`", "").Replace("*", "").Replace("\"", ""));
            }

            return lines;
        }

        static IEnumerable<string> Sentences(string answer) => Lines(answer).SelectMany(l => Sentence.Split(l));

        internal static List<Claim> Extract(string answer)
        {
            var claims = new List<Claim>();
            void Add(string name, string? place, bool only = false)
            {
                var bare = name.IndexOf('<') is int i && i > 0 ? name.Substring(0, i) : name;
                var claim = new Claim(bare, place, only);
                bool code = bare.Any(char.IsUpper) || bare[0] == '_' || IsFile(bare); // not "problem"
                if (bare.Length > 2 && code && !claims.Contains(claim)) claims.Add(claim);
            }

            string[]? header = null;
            string? onlyIn = null;
            int onlyIndent = -1;
            foreach (var line in Lines(answer))
            {
                if (line.TrimStart().StartsWith("|", StringComparison.Ordinal))
                {
                    onlyIn = null;
                    var cells = line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                    if (header is null) header = cells;
                    else if (!Separator.IsMatch(line.Trim()) && OnlyNames.Match(Asides.Replace(cells[0], "")) is { Success: true } row)
                    {
                        for (int c = 1; c < Math.Min(cells.Length, header.Length); c++)
                        {
                            if (!NoCell.IsMatch(cells[c])) continue;
                            foreach (Capture n in row.Groups["n"].Captures) Add(n.Value, PlaceOfHeader(header[c]));
                        }
                    }

                    continue;
                }

                header = null;
                if (line.Trim().Length == 0) continue;
                if (onlyIn is not null)
                {
                    // The list under "Only in ShopA:"; its inner lists are about the members.
                    if (Bullet.Match(line) is { Success: true } b)
                    {
                        int indent = b.Groups["indent"].Length;
                        if (onlyIndent < 0) onlyIndent = indent;
                        if (indent <= onlyIndent && Leading.Match(b.Groups["text"].Value) is { Success: true } item)
                        {
                            foreach (Capture n in item.Groups["n"].Captures) Add(n.Value, onlyIn, only: true);
                        }

                        continue;
                    }

                    onlyIn = null;
                }

                foreach (var sentence in Sentence.Split(line))
                {
                    if (Conditional.IsMatch(sentence)) continue;
                    foreach (Match m in Missing.SelectMany(r => r.Matches(sentence).Cast<Match>()))
                    {
                        var place = m.Groups["p"].Success ? m.Groups["p"].Value : null;
                        if (place is null)
                        {
                            var before = PlaceBefore.Matches(sentence.Substring(0, m.Index)).Cast<Match>().LastOrDefault();
                            place = before?.Groups["p"].Value;
                        }

                        foreach (Capture n in m.Groups["n"].Captures) Add(n.Value, place);
                    }

                    if (NameOnly.Match(sentence) is { Success: true } o)
                    {
                        foreach (Capture n in o.Groups["n"].Captures) Add(n.Value, o.Groups["p"].Value, only: true);
                    }
                }

                if (Only.Match(line) is { Success: true } heading && !NameOnly.IsMatch(line))
                {
                    var after = line.Substring(heading.Index + heading.Length);
                    int colon = after.IndexOf(':');
                    var list = colon < 0 ? "" : after.Substring(colon + 1).Trim().TrimEnd('.');
                    if (list.Length > 0)
                    {
                        if (OnlyNames.Match(Asides.Replace(list, "")) is { Success: true } all)
                        {
                            foreach (Capture n in all.Groups["n"].Captures) Add(n.Value, heading.Groups["p"].Value, only: true);
                        }
                    }
                    else if (colon >= 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal) || after.Trim().Length < 20)
                    {
                        onlyIn = heading.Groups["p"].Value;
                        onlyIndent = -1;
                    }
                }
            }

            return claims;
        }

        /// <summary>"ShopB 프로젝트", "ShopB (new)" and "In ShopB" are about ShopB.</summary>
        static string PlaceOfHeader(string cell) =>
            Regex.Match(cell, @"(?<!\S)(?!in\b)[A-Za-z0-9_./\\\-]*[A-Za-z0-9_]", Options, MatchLimit) is { Success: true } m ? m.Value : cell;

        /// <summary>The projects and folders an answer can name.</summary>
        sealed class Places
        {
            readonly Dictionary<string, string> _projects = new(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string?> _folders = new(StringComparer.OrdinalIgnoreCase);
            readonly List<string> _files;
            readonly string _root;

            public Places(string root, IReadOnlyList<string> outside, List<string> files)
            {
                _root = root;
                _files = files;
                var projects = files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var p in projects) AddProject(Path.GetFileNameWithoutExtension(p), Path.GetDirectoryName(p)!);
                foreach (var p in projects) AddProject(Path.GetFileName(Path.GetDirectoryName(p)!), Path.GetDirectoryName(p)!);
                foreach (var f in outside.Append(root)) AddProject(Path.GetFileName(f), f);
                foreach (var folder in files.Select(f => Path.GetDirectoryName(f)!).Distinct(PathUtil.Comparer))
                {
                    var name = Path.GetFileName(folder);
                    _folders[name] = _folders.ContainsKey(name) ? null : folder; // two of that name: not known which is meant
                }
            }

            void AddProject(string name, string folder)
            {
                if (name.Length > 0 && !_projects.ContainsKey(name)) _projects[name] = folder;
            }

            public string? Find(string place)
            {
                if (_projects.TryGetValue(place, out var project)) return project;
                if (_folders.TryGetValue(place, out var folder)) return folder;
                if (place.IndexOfAny(new[] { '/', '\\' }) < 0 || place.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
                try
                {
                    var full = PathUtil.Normalize(Path.Combine(_root, place));
                    return _files.Any(f => PathUtil.IsUnder(full, f)) ? full : null;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
                {
                    return null;
                }
            }

            /// <summary>Of two projects that are compared, the one that <paramref name="place"/> is not.</summary>
            public string? Other(string place, string request, string answer)
            {
                if (Find(place) is not { } here) return null;
                foreach (var text in new[] { request, answer })
                {
                    var named = _projects.Where(p => HasWord(text, p.Key)).Select(p => p.Value).Distinct(PathUtil.Comparer).ToList();
                    if (named.Count == 1 && !PathUtil.IsUnder(_root, named[0])) named.Add(_root);
                    if (named.Count == 2 && named.Contains(here, PathUtil.Comparer)) return named.First(n => !n.Equals(here, PathUtil.Comparison));
                }

                return null;
            }

            /// <summary>The files of a folder, without those of a project further down: "App" does not mean "App/Tests".</summary>
            public List<string> FilesOf(string folder)
            {
                var deeper = _projects.Values.Where(p => p.Length > folder.Length && PathUtil.IsUnder(folder, p)).Distinct(PathUtil.Comparer).ToList();
                return _files.Where(f => PathUtil.IsUnder(folder, f) && !deeper.Any(d => PathUtil.IsUnder(d, f))).ToList();
            }

            /// <summary>The innermost project folder of a file, or the opened folder.</summary>
            public string Of(string file) => _projects.Values.Where(p => PathUtil.IsUnder(p, file)).OrderByDescending(p => p.Length).FirstOrDefault() ?? _root;

            public string NameOf(string folder) => _projects.FirstOrDefault(p => p.Value.Equals(folder, PathUtil.Comparison)).Key ?? Path.GetFileName(folder);
        }
    }
}
