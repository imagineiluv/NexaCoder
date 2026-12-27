using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A name that a file does not declare, but another one does. The class of a window is in two files: an 8B model asked for MainForm.orderGrid in MainForm.cs
    /// seven times, and was told each time what else is there. It is in MainForm.Designer.cs.
    /// </summary>
    static class DeclaredElsewhere
    {
        const int MaxShown = 5;

        /// <summary>As with the connected code under a read: a large repository is indexed the first time.</summary>
        static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(5);

        /// <summary>The declarations of exactly this name in other files of the repository, those of a type that the file has a part of first. Never throws, but when it is cancelled.</summary>
        /// <param name="own">The declarations of the file itself.</param>
        public static async Task<IReadOnlyList<SymbolIndex.Hit>> FindAsync(SymbolIndex? index, ToolContext context, string file, string symbol, IReadOnlyList<CodeSymbol> own, CancellationToken cancellationToken)
        {
            var hits = await SearchAsync(index, context, file, symbol, cancellationToken).ConfigureAwait(false);
            var types = new HashSet<string>(own.Where(s => s.IsType).Select(s => s.QualifiedName), StringComparer.Ordinal);
            var parts = hits.Where(h => types.Contains(h.Entry.Container)).ToList();
            return parts.Count > 0 ? parts : hits;
        }

        /// <summary>Where the name is, or for "Type.Member" what the type has instead, as text for the model; null when neither is known.</summary>
        public static async Task<string?> DescribeAsync(SymbolIndex? index, ToolContext context, string file, string symbol, IReadOnlyList<SymbolIndex.Hit> hits, CancellationToken cancellationToken)
        {
            if (hits.Count > 0)
            {
                return $"It is declared in {string.Join(", ", hits.Take(MaxShown).Select(h => $"{context.Display(h.File)}:{h.Entry.Line}"))}{(hits.Count > MaxShown ? $" and {hits.Count - MaxShown} other places" : "")}.";
            }

            var (container, name) = CSharpStructure.SplitQuery(symbol);
            if (container is null) return null;
            var types = (await SearchAsync(index, context, file, container, cancellationToken).ConfigureAwait(false)).Where(h => h.Entry.IsType).ToList();
            if (types.Count == 0 || types.Select(t => t.Entry.Container).Distinct().Count() > 1) return null;
            var full = types[0].Entry.Container.Length == 0 ? types[0].Entry.Name : types[0].Entry.Container + "." + types[0].Entry.Name;
            var members = types.SelectMany(t => index!.Entries(t.File)).Where(e => e.Container == full).Select(e => e.Name).Distinct().ToList();
            return $"{types[0].Entry.Name} is in {string.Join(" and ", types.Take(MaxShown).Select(t => context.Display(t.File)))}, and has no {name}" +
                   (members.Count == 0 ? "." : $". It has: {string.Join(", ", members.Take(30))}{(members.Count > 30 ? ", ..." : "")}.");
        }

        static async Task<IReadOnlyList<SymbolIndex.Hit>> SearchAsync(SymbolIndex? index, ToolContext context, string file, string symbol, CancellationToken cancellationToken)
        {
            if (index is null || !context.IsInsideRoot(file)) return Array.Empty<SymbolIndex.Hit>();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await Task.Run(() =>
                {
                    var files = context.Walker.EnumerateFiles(context.Root).Where(SyntaxChecker.IsCSharp).Take(ToolHelpers.MaxSources).ToList();
                    index.Refresh(files, context.Limits.MaxFileBytes, limit.Token);
                    var exact = index.Search(files, symbol, null, int.MaxValue).Where(h => h.Score == 100 && !PathUtil.Comparer.Equals(h.File, file)).ToList();

                    // "Order" is the class, not its constructor.
                    return (IReadOnlyList<SymbolIndex.Hit>)(exact.Any(h => h.Entry.IsType) ? exact.Where(h => h.Entry.IsType).ToList() : exact);
                }, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Array.Empty<SymbolIndex.Hit>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                return Array.Empty<SymbolIndex.Hit>();
            }
        }
    }
}
