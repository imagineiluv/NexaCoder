using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;

namespace NexaCoder.Tools.Web
{
    /// <summary>A fetched page, converted to text.</summary>
    public sealed record WebPage(Uri Url, int Status, string ContentType, string Title, string Text, bool Cut);

    /// <summary>The page moved to another host: the model is told, and fetching there needs its own approval.</summary>
    public sealed class WebRedirectException : Exception
    {
        public WebRedirectException(Uri target)
            : base("redirected to " + target.AbsoluteUri) => Target = target;

        public Uri Target { get; }
    }

    /// <summary>
    /// HTTP for the web tools: redirects are followed only on the same host, every address is checked against the local
    /// network (so a page cannot point the agent at internal services), downloads are capped, and pages are kept 15 minutes.
    /// </summary>
    public sealed class WebAccess : IDisposable
    {
        const int MaxRedirects = 5;
        static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(15);
        static readonly Regex MetaCharset = new(@"<meta[^>]+charset\s*=\s*[""']?([\w-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex GitHubBlob = new(@"^https://github\.com/([^/]+)/([^/]+)/blob/(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // A long run of letters and digits in a URL's path or query: a key, a token, or data being carried out.
        static readonly Regex LongToken = new(@"[A-Za-z0-9+/_=-]{40,}", RegexOptions.CultureInvariant);

        readonly HttpClient _http;
        readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
        readonly bool _proxied;
        readonly Dictionary<string, (DateTime At, WebPage Page)> _cache = new(StringComparer.Ordinal);

        public WebAccess(WebOptions options, HttpMessageHandler? handler = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
        {
            Options = options;
            var proxy = options.Proxy?.Trim() ?? "system";
            _proxied = !proxy.Equals("none", StringComparison.OrdinalIgnoreCase);
            _http = new HttpClient(new PolicyHandler(handler ?? CreateHandler(proxy), CompanyPolicy.Current.RefuseWeb, reason => new InvalidOperationException(reason)), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("NexaCoder/1.0 (coding agent)");
            _resolve = resolve ?? ((host, _) => Dns.GetHostAddressesAsync(host));
        }

        public WebOptions Options { get; }

        public void Dispose() => _http.Dispose();

        static HttpMessageHandler CreateHandler(string proxy)
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            if (proxy.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                handler.UseProxy = false;
            }
            else
            {
                // Company proxies usually want the signed-in user's Windows credentials.
                handler.UseProxy = true;
                if (!proxy.Equals("system", StringComparison.OrdinalIgnoreCase)) handler.Proxy = new WebProxy(proxy) { UseDefaultCredentials = true };
                handler.DefaultProxyCredentials = CredentialCache.DefaultCredentials;
            }

            return handler;
        }

        /// <summary>The URL to fetch: http becomes https (except for intranet hosts), GitHub file pages become their raw text.</summary>
        public Uri Normalize(Uri url)
        {
            if (GitHubBlob.Match(url.AbsoluteUri) is { Success: true } blob)
            {
                url = new Uri($"https://raw.githubusercontent.com/{blob.Groups[1].Value}/{blob.Groups[2].Value}/{blob.Groups[3].Value}");
            }

            if (url.Scheme == Uri.UriSchemeHttp && !IsPrivateHost(url.Host))
            {
                url = new UriBuilder(url) { Scheme = Uri.UriSchemeHttps, Port = url.IsDefaultPort ? -1 : url.Port }.Uri;
            }

            return url;
        }

        /// <summary>Why a URL should be shown to the user even for an allowed host, or null: it might carry data out.</summary>
        public static string? Unusual(Uri url)
        {
            if (url.AbsoluteUri.Length > 250) return "it is very long";
            if (url.UserInfo.Length > 0) return "it carries a user name or password";
            if (url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return "it names an IP address";
            if (LongToken.IsMatch(Uri.UnescapeDataString(url.PathAndQuery))) return "it carries a long code that could be data";
            return null;
        }

        public static bool MatchesHost(IEnumerable<string> patterns, string host)
        {
            foreach (var raw in patterns)
            {
                var pattern = raw.Trim().TrimEnd('.');
                if (pattern.Length == 0) continue;
                if (pattern.StartsWith("*.", StringComparison.Ordinal))
                {
                    var suffix = pattern.Substring(1);
                    if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || host.Equals(pattern.Substring(2), StringComparison.OrdinalIgnoreCase)) return true;
                }
                else if (host.Equals(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        bool IsPrivateHost(string host) => MatchesHost(Options.PrivateHosts, host);

        /// <summary>A page fetched in the last 15 minutes, or null.</summary>
        public WebPage? Cached(Uri url)
        {
            lock (_cache)
            {
                if (_cache.TryGetValue(url.AbsoluteUri, out var entry) && DateTime.UtcNow - entry.At < CacheTime) return entry.Page;
            }

            return null;
        }

        /// <summary>Fetches a page. Redirects to another host throw <see cref="WebRedirectException"/>; refusals throw <see cref="InvalidOperationException"/>.</summary>
        public async Task<WebPage> FetchAsync(Uri url, CancellationToken cancellationToken)
        {
            if (Cached(url) is { } cached) return cached;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, Options.TimeoutSeconds)));
            var current = url;
            for (int hop = 0; ; hop++)
            {
                await CheckAddressAsync(current, timeout.Token);
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.Accept.ParseAdd("text/markdown, text/html;q=0.9, text/plain;q=0.8, application/json;q=0.7, */*;q=0.1");
                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException($"{current.Host} did not answer within {Options.TimeoutSeconds}s.");
                }
                catch (HttpRequestException ex)
                {
                    throw new InvalidOperationException($"Cannot reach {current.Host}: {Innermost(ex).Message}");
                }

                using (response)
                {
                    int status = (int)response.StatusCode;
                    if (status is >= 300 and < 400 && response.Headers.Location is { } location)
                    {
                        var target = Normalize(location.IsAbsoluteUri ? location : new Uri(current, location));
                        if (hop >= MaxRedirects) throw new InvalidOperationException($"Too many redirects, last to {target.AbsoluteUri}.");
                        if (target.Scheme is not ("http" or "https")) throw new InvalidOperationException($"Redirected to {target.Scheme}:, which is not fetched.");
                        if (!target.Host.Equals(current.Host, StringComparison.OrdinalIgnoreCase)) throw new WebRedirectException(target);
                        current = target;
                        continue;
                    }

                    var page = await ReadAsync(current, response, timeout.Token, cancellationToken);
                    lock (_cache) _cache[url.AbsoluteUri] = (DateTime.UtcNow, page);
                    return page;
                }
            }
        }

        async Task<WebPage> ReadAsync(Uri url, HttpResponseMessage response, CancellationToken token, CancellationToken userToken)
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            int status = (int)response.StatusCode;
            if (mediaType.Length > 0 && !IsText(mediaType))
            {
                var size = response.Content.Headers.ContentLength is long length ? $", {length / 1024:N0} KB" : "";
                throw new InvalidOperationException($"{url.AbsoluteUri} is {mediaType}{size}, which web_fetch cannot show (it reads text and HTML pages).");
            }

            // .NET Framework reads take no cancellation token: disposing the response aborts a blocked read.
            using var abort = token.Register(() => response.Dispose());
            byte[] bytes;
            bool cut;
            try
            {
                using var stream = await response.Content.ReadAsStreamAsync();
                (bytes, cut) = await ReadCappedAsync(stream, Math.Max(64 * 1024, Options.MaxDownloadBytes));
            }
            catch (Exception ex) when (token.IsCancellationRequested && !userToken.IsCancellationRequested && ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($"{url.Host} did not finish sending the page within {Options.TimeoutSeconds}s.");
            }

            var text = Decode(bytes, response.Content.Headers.ContentType?.CharSet, mediaType);
            bool html = mediaType.Length == 0 ? text.TrimStart().StartsWith("<", StringComparison.Ordinal) : mediaType.Contains("html");
            if (html)
            {
                var (title, body) = HtmlText.Convert(text, url);
                return new WebPage(url, status, mediaType, title, body, cut);
            }

            if (mediaType is "text/markdown" or "text/x-markdown")
            {
                var (mdTitle, markdown) = HtmlText.Markdown(text, url);
                return new WebPage(url, status, mediaType, mdTitle, markdown, cut);
            }

            return new WebPage(url, status, mediaType, "", HtmlText.CleanText(text), cut);
        }

        static bool IsText(string mediaType) =>
            mediaType.StartsWith("text/", StringComparison.Ordinal) || mediaType.EndsWith("+json", StringComparison.Ordinal) ||
            mediaType.EndsWith("+xml", StringComparison.Ordinal) || mediaType is "application/json" or "application/xml" or "application/javascript"
                or "application/x-yaml" or "application/yaml" or "application/toml";

        static async Task<(byte[] Bytes, bool Cut)> ReadCappedAsync(Stream stream, int max)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length)) > 0)
            {
                int take = Math.Min(read, max - (int)buffer.Length);
                buffer.Write(chunk, 0, take);
                if (buffer.Length >= max) return (buffer.ToArray(), true);
            }

            return (buffer.ToArray(), false);
        }

        static string Decode(byte[] bytes, string? charset, string mediaType)
        {
            Encoding? encoding = null;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) encoding = Encoding.UTF8;
            else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) encoding = Encoding.Unicode;
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) encoding = Encoding.BigEndianUnicode;
            encoding ??= Named(charset);
            if (encoding is null && (mediaType.Length == 0 || mediaType.Contains("html")))
            {
                var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
                if (MetaCharset.Match(head) is { Success: true } meta) encoding = Named(meta.Groups[1].Value);
            }

            var text = (encoding ?? Encoding.UTF8).GetString(bytes);
            return text.Length > 0 && text[0] == '﻿' ? text.Substring(1) : text;

            static Encoding? Named(string? name)
            {
                if (string.IsNullOrWhiteSpace(name)) return null;
                try
                {
                    return Encoding.GetEncoding(name!.Trim().Trim('"'));
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// Refuses a host on the local network (loopback, private, link-local) unless web.privateHosts names it. Behind a proxy
        /// a name that does not resolve here is left to the proxy.
        /// </summary>
        async Task CheckAddressAsync(Uri url, CancellationToken cancellationToken)
        {
            if (IsPrivateHost(url.Host)) return;
            IPAddress[] addresses;
            if (IPAddress.TryParse(url.Host.Trim('[', ']'), out var literal))
            {
                addresses = new[] { literal };
            }
            else
            {
                try
                {
                    addresses = await _resolve(url.Host, cancellationToken);
                }
                catch (SocketException) when (_proxied)
                {
                    return;
                }
                catch (SocketException ex)
                {
                    throw new InvalidOperationException($"Cannot find {url.Host}: {ex.Message}");
                }
            }

            var local = addresses.FirstOrDefault(IsLocal);
            if (local is not null)
            {
                throw new InvalidOperationException(
                    $"{url.Host} is on the local network ({local}), which web_fetch does not reach unless web.privateHosts in your settings names it.");
            }
        }

        public static bool IsLocal(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6None) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return true;
                var b6 = address.GetAddressBytes();
                return (b6[0] & 0xFE) == 0xFC; // fc00::/7, unique local
            }

            var b = address.GetAddressBytes();
            return b[0] == 10 || b[0] == 0 || b[0] == 127 || b[0] >= 224
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        static Exception Innermost(Exception ex)
        {
            while (ex.InnerException is not null) ex = ex.InnerException;
            return ex;
        }

        /// <summary>Where a redirecting link (a search result that goes through the search engine) leads, or null. Never throws.</summary>
        public async Task<Uri?> RedirectTargetAsync(Uri link, CancellationToken cancellationToken)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await CheckAddressAsync(link, timeout.Token);
                using var request = new HttpRequestMessage(HttpMethod.Get, link);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location) return null;
                var target = location.IsAbsoluteUri ? location : new Uri(link, location);
                return target.Scheme is "http" or "https" ? target : null;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or InvalidOperationException or OperationCanceledException or UriFormatException)
            {
                return null;
            }
        }

        /// <summary>A GET or POST for web_search, to the search service the settings name (which may be on the intranet).</summary>
        public async Task<string> SendJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, Options.TimeoutSeconds)));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var response = await _http.SendAsync(request, timeout.Token);
                var body = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    var shown = body.Length > 300 ? body.Substring(0, 300) + "..." : body;
                    throw new InvalidOperationException($"HTTP {(int)response.StatusCode} from {request.RequestUri!.Host}: {shown}");
                }

                return body;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"{request.RequestUri!.Host} did not answer within {Options.TimeoutSeconds}s.");
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException($"Cannot reach {request.RequestUri!.Host}: {Innermost(ex).Message}");
            }
        }
    }
}
