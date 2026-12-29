using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>The C# files of the repository for <see cref="FixPipeline"/>, from the symbol index.</summary>
    public sealed class CodeMap : ICodeMap
    {
        const int MaxPerName = 3;
        const int MaxTypes = 3;
        const int MaxSetters = 6;

        /// <summary>A message quoted in a bug report is usually a string in the code.</summary>
        static readonly Regex Quoted = new("[\"“‘'`「](?<text>[^\"”’'`」\r\n]{4,120})[\"”’'`」]", RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        readonly SymbolIndex _index;
        List<string> _sources = new();

        public CodeMap(ToolContext context, SymbolIndex index)
        {
            _context = context;
            _index = index;
        }

        public IReadOnlyList<CodeFile> Files(string request, IReadOnlyCollection<string> sure, CancellationToken cancellationToken)
        {
            var all = _context.Walker.EnumerateFiles(_context.Root).Take(50_000).ToList();
            _sources = all.Where(f => SyntaxChecker.IsCSharp(f) && !ProjectScanner.IsGenerated(f) && _context.Permissions.Evaluate("read", _context.Display(f)) == PermissionEffect.Allow).ToList();
            _index.Refresh(_sources, _context.Limits.MaxFileBytes, cancellationToken);
            var compiled = CompiledFiles.Of(_context.Root, all);

            var named = new HashSet<string>(Named(request.Replace('@', ' '), cancellationToken), PathUtil.Comparer);
            var start = new HashSet<string>(sure, PathUtil.Comparer);
            start.UnionWith(named);
            var rank = RequestMap.Ranks(_index, _sources, request, start, cancellationToken);

            // The code under test comes before its tests, unless they are what the request names.
            return Enumerable.Range(0, _sources.Count)
                .Where(i => _index.Entries(_sources[i]).Count > 0)
                .Select(i => (File: _sources[i], Path: _context.Display(_sources[i]), Rank: rank?[i] ?? 0))
                .Select(f => (f.File, f.Path, Rank: f.Rank * (start.Contains(f.File) ? 1 : compiled.IsLeftOut(f.File) ? 0.1 : RequestMap.IsAside(f.Path) ? 0.3 : 1), Aside: RequestMap.IsAside(f.Path) || compiled.IsLeftOut(f.File)))
                .OrderByDescending(f => named.Contains(f.File)).ThenByDescending(f => f.Rank).ThenBy(f => f.Aside).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Select(f => new CodeFile(f.Path, RequestMap.Describe(_index.Entries(f.File), MaxTypes), _index.Entries(f.File).Where(e => e.IsType).Select(e => e.Name).ToList(), named.Contains(f.File)))
                .ToList();
        }

        /// <summary>Files whose name, whose declarations or whose strings the request mentions.</summary>
        IEnumerable<string> Named(string request, CancellationToken cancellationToken)
        {
            var (files, names) = RequestLocator.Extract(request);
            foreach (var file in files)
            {
                var wanted = "/" + file.Replace('\\', '/').TrimStart('.', '/');
                foreach (var f in _sources.Where(f => ("/" + _context.Display(f)).EndsWith(wanted, StringComparison.OrdinalIgnoreCase)).Take(MaxPerName)) yield return f;
            }

            foreach (var (name, sure) in names)
            {
                var hits = _index.Search(_sources, name, sure ? null : "type", 50).Where(h => h.Score >= (sure ? 90 : 100)).Select(h => h.File).Distinct(PathUtil.Comparer).ToList();
                if (hits.Count <= MaxPerName) foreach (var f in hits) yield return f;
            }

            var phrases = Quoted.Matches(request).Cast<Match>().Select(m => m.Groups["text"].Value.Trim()).Where(t => t.Length >= 4).Distinct().Take(5).ToList();
            if (phrases.Count == 0) yield break;
            var found = phrases.ToDictionary(p => p, _ => new List<string>());
            foreach (var f in _sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string text;
                try
                {
                    text = TextFile.Read(f).Text;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var p in phrases.Where(p => text.IndexOf(p, StringComparison.Ordinal) >= 0)) found[p].Add(f);
            }

            foreach (var f in found.Values.Where(v => v.Count <= MaxPerName).SelectMany(v => v)) yield return f;
        }

        public IReadOnlyList<CodeMember> Members(string path)
        {
            var full = _context.ResolvePath(path);
            return _index.Entries(full).Select(e => Member(full, e)).ToList();
        }

        public IReadOnlyList<CodeMember> Find(string name) =>
            _index.Search(_sources, name, null, 20).Where(h => h.Score >= 90).Select(h => Member(h.File, h.Entry)).ToList();

        public IReadOnlyList<CodeMember> Types(IReadOnlyList<string> names)
        {
            var wanted = new HashSet<string>(names, StringComparer.Ordinal);
            var found = _sources.SelectMany(f => _index.Entries(f).Where(e => e.IsType && wanted.Contains(e.Name)).Select(e => (File: f, Entry: e))).ToLookup(x => x.Entry.Name, StringComparer.Ordinal);
            return names.Distinct(StringComparer.Ordinal).SelectMany(n => found[n].Take(MaxPerName)).Select(x => Member(x.File, x.Entry)).ToList();
        }

        public IReadOnlyList<(string Name, CodeMember Member)> Setters(IReadOnlyList<string> names, Func<string, bool> isTest)
        {
            var result = new List<(string, CodeMember)>();
            var code = _sources.Where(f => !isTest(_context.Display(f))).ToList();
            var trees = new Dictionary<string, SyntaxNode>(PathUtil.Comparer);
            foreach (var name in names.Distinct(StringComparer.Ordinal))
            {
                if (!code.Any(f => _index.Entries(f).Any(e => e.Name == name && e.Kind is "property" or "field"))) continue;
                var found = new List<(CodeMember Member, bool Creates)>();
                foreach (var file in code.Where(f => _index.Names(f).Contains(name)))
                {
                    if (!trees.TryGetValue(file, out var root)) trees[file] = root = CSharpStructure.Parse(Text(file)).GetRoot();
                    foreach (var target in root.DescendantNodes().Select(Target).Where(t => t is not null && NameOf(t) == name))
                    {
                        int line = root.SyntaxTree.GetLineSpan(target!.Span).StartLinePosition.Line + 1;
                        var member = _index.Entries(file).Where(e => !e.IsType && e.Line <= line && e.EndLine >= line).OrderBy(e => e.EndLine - e.Line).FirstOrDefault();
                        if (member is not null) found.Add((Member(file, member), member.Kind == "ctor" || target.Parent?.Parent is InitializerExpressionSyntax));
                    }
                }

                var members = (found.Any(f => !f.Creates) ? found.Where(f => !f.Creates) : found).Select(f => f.Member).Distinct().ToList();

                // What is set everywhere shows no place to look at.
                if (members.Count <= MaxSetters) result.AddRange(members.Select(m => (name, m)));
            }

            return result;
        }

        /// <summary>What an assignment, ++ or -- changes.</summary>
        static SyntaxNode? Target(SyntaxNode node) => node switch
        {
            AssignmentExpressionSyntax a => a.Left,
            PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression) => p.Operand,
            PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression) => p.Operand,
            _ => null,
        };

        static string? NameOf(SyntaxNode? target) => target switch
        {
            IdentifierNameSyntax n => n.Identifier.ValueText,
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            _ => null,
        };

        public IReadOnlyList<TestClass> TestClasses(IReadOnlyList<CodeFile> files) =>
            files.Where(f => _index.Names(_context.ResolvePath(f.Path)).Any(RelatedTests.TestAttributes.Contains)).SelectMany(f => TestWriter.Classes(f.Path, Text(f.Path))).ToList();

        public string Excerpt(TestClass test, int tokens) => TestWriter.Excerpt(test, Text(test.Path), tokens);

        public (NewTest? Test, string Problem) ReadTest(TestClass target, string answer) => TestWriter.Read(target, Text(target.Path), answer);

        public (string Failed, string Next)? NotReached(TestClass target, NewTest test, int line) => TestWriter.NotReached(target, Text(target.Path), test, line);

        string Text(string path)
        {
            try
            {
                return TextFile.Read(_context.ResolvePath(path)).Text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "";
            }
        }

        /// <summary>The name as a caller writes it: with its types, without the namespace.</summary>
        CodeMember Member(string file, SymbolIndex.Entry e)
        {
            var types = _index.Entries(file).Where(t => t.IsType && t.Line <= e.Line && t.EndLine >= e.EndLine && !ReferenceEquals(t, e)).OrderBy(t => t.Line).ThenByDescending(t => t.EndLine).Select(t => t.Name);
            var signature = e.Signature.Length > 160 ? e.Signature.Substring(0, 160) + "..." : e.Signature;
            return new CodeMember(_context.Display(file), string.Join(".", types.Concat(new[] { e.Name })), e.Kind, signature, e.Line, e.EndLine);
        }
    }
}
