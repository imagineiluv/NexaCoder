using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Tools.Web
{
    /// <summary>One result of a search: the page's title, address and the text the search engine shows for it.</summary>
    public sealed class SearchHit
    {
        public SearchHit(string title, string url, string snippet)
        {
            Title = title;
            Url = url;
            Snippet = snippet;
        }

        public string Title { get; }
        public string Url { get; }
        public string Snippet { get; }
    }

    /// <summary>What a browser found for a search: the results, and the answer box when the engine shows one.</summary>
    public sealed class BrowserSearchResult
    {
        public BrowserSearchResult(IReadOnlyList<SearchHit> hits, string answer)
        {
            Hits = hits;
            Answer = answer;
        }

        public IReadOnlyList<SearchHit> Hits { get; }
        public string Answer { get; }
    }

    /// <summary>
    /// Searches Google in a real browser, because Google gives results only to browsers that run JavaScript. The desktop app
    /// provides one (Edge WebView2); the console has none, so web.search.provider "google" works only in the desktop app.
    /// Throws <see cref="System.InvalidOperationException"/> with a message for the model when the search cannot be done.
    /// </summary>
    public interface IBrowserSearch
    {
        Task<BrowserSearchResult> GoogleAsync(string query, string? language, CancellationToken cancellationToken);
    }
}
