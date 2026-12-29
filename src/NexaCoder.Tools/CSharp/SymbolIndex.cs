using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>In-memory index of C# declarations per file, refreshed when a file's timestamp or size changes.</summary>
    public sealed class SymbolIndex
    {
        public sealed record Entry(string Kind, string Name, string Container, string Signature, int Line, int EndLine)
        {
            public bool IsType => Kind is "class" or "struct" or "interface" or "record" or "record struct" or "enum" or "delegate" or "extension";
        }

        public sealed record Hit(string File, Entry Entry, int Score);

        readonly ConcurrentDictionary<string, (DateTime WriteTime, long Length, Entry[] Entries, string[] Names, CodeLinks Links, CodeCalls Calls)> _files = new(PathUtil.Comparer);

        public int FileCount => _files.Count;

        /// <summary>The declarations of a file; empty when it was not indexed.</summary>
        internal IReadOnlyList<Entry> Entries(string file) => _files.TryGetValue(file, out var data) ? data.Entries : Array.Empty<Entry>();

        /// <summary>The names in a file that start with a capital letter: the types it may use are among them.</summary>
        internal IReadOnlyList<string> Names(string file) => _files.TryGetValue(file, out var data) ? data.Names : Array.Empty<string>();

        /// <summary>What a file sets in other objects and hands on to other code.</summary>
        internal CodeLinks Links(string file) => _files.TryGetValue(file, out var data) ? data.Links : CodeLinks.None;

        /// <summary>What a file calls, and the handlers it connects.</summary>
        internal CodeCalls Calls(string file) => _files.TryGetValue(file, out var data) ? data.Calls : CodeCalls.None;

        public void Refresh(IReadOnlyList<string> files, long maxFileBytes, CancellationToken cancellationToken)
        {
            Parallel.ForEach(files, new ParallelOptions { CancellationToken = cancellationToken }, file =>
            {
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists || info.Length > maxFileBytes) return;
                }
                catch (IOException)
                {
                    return;
                }

                if (_files.TryGetValue(file, out var cached) && cached.WriteTime == info.LastWriteTimeUtc && cached.Length == info.Length) return;

                try
                {
                    var text = TextFile.Read(file).Text;
                    var tree = CSharpStructure.Parse(text);
                    var root = tree.GetRoot(cancellationToken);
                    var names = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText)
                        .Where(n => n.Length > 0 && char.IsUpper(n[0])).Distinct().ToArray();
                    var entries = CSharpStructure.Collect(tree)
                        .Where(s => s.Kind != "namespace")
                        .Select(s => new Entry(s.Kind, s.Name, s.Container, s.Signature, s.StartLine, s.EndLine))
                        .ToArray();
                    _files[file] = (info.LastWriteTimeUtc, info.Length, entries, names, CodeLinks.Collect(root), CodeCalls.Collect(root));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            });
        }

        public List<Hit> Search(IEnumerable<string> files, string query, string? kind, int max)
        {
            var (container, name) = CSharpStructure.SplitQuery(query);
            if (name.Length == 0) return new List<Hit>();

            var hits = new List<Hit>();
            foreach (var file in files)
            {
                if (!_files.TryGetValue(file, out var data)) continue;
                foreach (var e in data.Entries)
                {
                    if (!KindMatches(e, kind)) continue;
                    if (container is not null && !ContainerMatches(e.Container, container)) continue;
                    int score = Score(e.Name, name);
                    if (score > 0) hits.Add(new Hit(file, e, score));
                }
            }

            return hits
                .OrderByDescending(h => h.Score)
                .ThenByDescending(h => h.Entry.IsType)
                .ThenBy(h => h.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.Entry.Line)
                .Take(max)
                .ToList();
        }

        static int Score(string candidate, string query)
        {
            if (candidate == query) return 100;
            if (candidate.Equals(query, StringComparison.OrdinalIgnoreCase)) return 90;
            if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 60;
            if (candidate.Contains(query, StringComparison.OrdinalIgnoreCase)) return 40;
            return 0;
        }

        static bool ContainerMatches(string actual, string wanted) =>
            actual.Equals(wanted, StringComparison.OrdinalIgnoreCase)
            || actual.EndsWith("." + wanted, StringComparison.OrdinalIgnoreCase);

        static bool KindMatches(Entry e, string? kind) => (kind ?? "any").ToLowerInvariant() switch
        {
            "" or "any" or "all" => true,
            "type" or "class" => e.IsType,
            "method" or "function" => e.Kind is "method" or "operator",
            "property" => e.Kind is "property" or "indexer",
            "field" => e.Kind is "field" or "const",
            "ctor" or "constructor" => e.Kind == "ctor",
            "event" => e.Kind == "event",
            _ => true,
        };
    }
}
