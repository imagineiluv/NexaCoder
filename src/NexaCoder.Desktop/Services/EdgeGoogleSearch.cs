using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using NexaCoder.Tools.Web;

namespace NexaCoder.Desktop.Services
{
    /// <summary>
    /// Searches Google in Edge (WebView2, part of Windows 10/11), because Google gives results only to a browser that runs
    /// JavaScript. The browser sits in a window off the screen; when Google asks to confirm that a person is searching, the
    /// window comes on screen so the user can answer, and the search goes on after that. Cookies stay in
    /// %LOCALAPPDATA%\NexaCoder\WebView2, so Google asks rarely.
    /// </summary>
    public sealed class EdgeGoogleSearch : IBrowserSearch
    {
        const double OffScreen = -20000;

        // The results Google shows: each title (h3) in a link, the text around it, and the answer box.
        const string ReadResults = @"(() => {
  const out = [], seen = new Set();
  for (const h of document.querySelectorAll('#search a h3, #rso a h3, #botstuff a h3')) {
    const a = h.closest('a');
    if (!a || !a.href) continue;
    let href = a.href;
    try { const u = new URL(href); if (/(^|\.)google\./.test(u.hostname) && u.pathname === '/url') href = u.searchParams.get('q') || u.searchParams.get('url') || href; } catch (e) {}
    if (!/^https?:/.test(href) || /^https?:\/\/([a-z]+\.)?google\.[a-z.]+\/(search|url|sorry)/.test(href) || seen.has(href)) continue;
    seen.add(href);
    const title = (h.innerText || '').trim();
    let box = a, text = '';
    for (let i = 0; i < 8 && box.parentElement; i++) {
      box = box.parentElement;
      text = (box.innerText || '').trim();
      if (text.length > title.length + 60) break;
    }
    text = text.split(title).join(' ').replace(/\s+/g, ' ').trim();
    out.push({ t: title, u: href, s: text.slice(0, 500) });
    if (out.length >= 10) break;
  }
  const box = document.querySelector('[data-attrid=""wa:/description""], .hgKElc, .IZ6rdc, .kno-rdesc span');
  return JSON.stringify({
    url: location.href,
    blocked: location.pathname.indexOf('/sorry/') >= 0 || !!document.querySelector('#captcha-form, form[action*=""sorry""]') || location.hostname.indexOf('consent.') === 0,
    results: out,
    answer: box ? (box.innerText || '').trim().slice(0, 800) : ''
  });
})()";

        readonly SemaphoreSlim _one = new(1, 1);
        Window? _window;
        WebView2? _view;
        TaskCompletionSource<string?>? _loaded;
        TaskCompletionSource<bool>? _answered;
        string? _missing;

        public Task<BrowserSearchResult> GoogleAsync(string query, string? language, CancellationToken cancellationToken)
        {
            var dispatcher = Application.Current?.Dispatcher ?? throw new InvalidOperationException("The desktop app is closing.");
            return dispatcher.InvokeAsync(() => SearchAsync(query, language, cancellationToken)).Task.Unwrap();
        }

        async Task<BrowserSearchResult> SearchAsync(string query, string? language, CancellationToken cancellationToken)
        {
            await _one.WaitAsync(cancellationToken);
            try
            {
                var view = await BrowserAsync();
                var url = "https://www.google.com/search?q=" + Uri.EscapeDataString(query) +
                          (string.IsNullOrWhiteSpace(language) ? "" : "&hl=" + Uri.EscapeDataString(language!.Trim()));
                var page = await LoadAsync(view, url, cancellationToken);
                if (page.Blocked)
                {
                    page = await AskUserAsync(view, cancellationToken);
                    if (page.Blocked) throw new InvalidOperationException("Google asked to confirm that a person is searching, and it was not answered.");
                }

                return new BrowserSearchResult(page.Hits, page.Answer);
            }
            finally
            {
                _one.Release();
            }
        }

        /// <summary>The browser window, made the first time: off the screen, not in the taskbar, closed with the main window.</summary>
        async Task<WebView2> BrowserAsync()
        {
            if (_view?.CoreWebView2 is not null) return _view;
            if (_missing is not null) throw new InvalidOperationException(_missing);
            var view = new WebView2();
            var window = new Window
            {
                Title = "NexaCoder: Google",
                Width = 1100,
                Height = 800,
                Left = OffScreen,
                Top = OffScreen,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Content = view,
                Owner = Application.Current.MainWindow,
            };

            // Closing it only puts it away: it is used again for the next search.
            window.Closing += (_, e) =>
            {
                e.Cancel = true;
                Hide(window);
                _answered?.TrySetResult(false);
            };
            window.Show();

            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexaCoder", "WebView2");
                var environment = await CoreWebView2Environment.CreateAsync(null, folder);
                await view.EnsureCoreWebView2Async(environment);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                _missing = "Google search needs the Microsoft Edge WebView2 Runtime, which is not installed on this PC.";
                window.Content = null;
                throw new InvalidOperationException(_missing);
            }

            var core = view.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.NewWindowRequested += (_, e) => e.Handled = true; // no pop-ups
            core.NavigationCompleted += (_, e) => _loaded?.TrySetResult(e.IsSuccess ? null : e.HttpStatusCode > 0 ? $"HTTP {e.HttpStatusCode}" : e.WebErrorStatus.ToString());
            core.SourceChanged += (_, _) =>
            {
                // After the user answered Google's question, Google goes on to the results.
                if (_answered is not null && core.Source.IndexOf("/search?", StringComparison.Ordinal) >= 0) _answered.TrySetResult(true);
            };

            _window = window;
            _view = view;
            return view;
        }

        async Task<Page> LoadAsync(WebView2 view, string url, CancellationToken cancellationToken)
        {
            _loaded = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.CoreWebView2.Navigate(url);
            var finished = await Task.WhenAny(_loaded.Task, Task.Delay(TimeSpan.FromSeconds(30), cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (finished != _loaded.Task) throw new InvalidOperationException("Google did not answer within 30 seconds.");
            var page = await ReadAsync(view, cancellationToken);
            // Google's "are you a person" page comes with HTTP 429: that is a question for the user, not a network problem.
            if (_loaded.Task.Result is { } error && !page.Blocked)
            {
                throw new InvalidOperationException($"Google could not be reached from this PC ({error}; check the proxy or the network).");
            }

            return page;
        }

        /// <summary>The results on the page, read again for a moment while Google is still filling it in.</summary>
        async Task<Page> ReadAsync(WebView2 view, CancellationToken cancellationToken)
        {
            var page = Page.Empty;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var json = await view.CoreWebView2.ExecuteScriptAsync(ReadResults);
                page = Page.Parse(json);
                if (page.Blocked || page.Hits.Count > 0 || page.Answer.Length > 0) return page;
                await Task.Delay(400, cancellationToken);
            }

            return page;
        }

        /// <summary>Shows the browser so the user can answer Google's question; waits up to three minutes.</summary>
        async Task<Page> AskUserAsync(WebView2 view, CancellationToken cancellationToken)
        {
            var window = _window!;
            _answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Title = "NexaCoder: Google wants to confirm that a person is searching. Answer here; the search goes on after that.";
            var owner = window.Owner;
            window.Left = owner is null ? 100 : owner.Left + Math.Max(0, (owner.ActualWidth - window.Width) / 2);
            window.Top = owner is null ? 100 : owner.Top + 40;
            window.ShowInTaskbar = true;
            window.Activate();
            try
            {
                using (cancellationToken.Register(() => _answered.TrySetCanceled()))
                {
                    var done = await Task.WhenAny(_answered.Task, Task.Delay(TimeSpan.FromMinutes(3)));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (done != _answered.Task || !_answered.Task.Result) return Page.Empty.AsBlocked();
                }

                _loaded = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                await Task.WhenAny(_loaded.Task, Task.Delay(TimeSpan.FromSeconds(15), cancellationToken));
                return await ReadAsync(view, cancellationToken);
            }
            finally
            {
                _answered = null;
                Hide(window);
            }
        }

        static void Hide(Window window)
        {
            window.Left = OffScreen;
            window.Top = OffScreen;
            window.ShowInTaskbar = false;
            window.Title = "NexaCoder: Google";
        }

        sealed class Page
        {
            public static readonly Page Empty = new(new List<SearchHit>(), "", false);

            Page(IReadOnlyList<SearchHit> hits, string answer, bool blocked)
            {
                Hits = hits;
                Answer = answer;
                Blocked = blocked;
            }

            public IReadOnlyList<SearchHit> Hits { get; }
            public string Answer { get; }
            public bool Blocked { get; }

            public Page AsBlocked() => new(Hits, Answer, true);

            /// <summary>ExecuteScriptAsync returns the script's value as JSON: here a string that holds JSON.</summary>
            public static Page Parse(string json)
            {
                try
                {
                    var text = JsonSerializer.Deserialize<string>(json);
                    if (string.IsNullOrEmpty(text)) return Empty;
                    using var document = JsonDocument.Parse(text!);
                    var root = document.RootElement;
                    var hits = new List<SearchHit>();
                    foreach (var item in root.GetProperty("results").EnumerateArray())
                    {
                        hits.Add(new SearchHit(item.GetProperty("t").GetString() ?? "", item.GetProperty("u").GetString() ?? "", item.GetProperty("s").GetString() ?? ""));
                    }

                    return new Page(hits, root.GetProperty("answer").GetString() ?? "", root.GetProperty("blocked").GetBoolean());
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    return Empty;
                }
            }
        }
    }
}
