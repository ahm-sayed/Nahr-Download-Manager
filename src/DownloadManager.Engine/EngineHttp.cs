using System.Net;

namespace DownloadManager.Engine;

public static class EngineHttp
{
    private const int MaxRedirects = 20;

    /// <summary>Returns true if the header carries authentication/session secrets that must never cross origins.</summary>
    public static bool IsSensitiveHeader(string name) =>
        name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns true when both URIs share the exact same scheme, host, and port.</summary>
    public static bool SameOrigin(Uri? a, Uri? b) =>
        a is not null && b is not null &&
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    /// <summary>
    /// Creates the engine's HttpClient with honest defaults and safe redirect handling:
    /// - Strips sensitive headers (Cookie, Authorization, Proxy-Authorization, X-Api-Key) on cross-origin
    ///   redirects and HTTPS-to-HTTP downgrades.
    /// - Cookies and automatic decompression are off so HTTP Range byte offsets match the wire representation.
    /// </summary>
    public static HttpClient Create(EngineOptions options)
    {
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = options.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var redirectHandler = new SafeRedirectHandler(sockets, MaxRedirects);
        var client = new HttpClient(redirectHandler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        // Honest defaults — every request will layer on per-download overrides supplied by the user.
        if (!string.IsNullOrWhiteSpace(options.UserAgent))
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", options.UserAgent);
        if (!string.IsNullOrWhiteSpace(options.Accept))
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", options.Accept);
        if (!string.IsNullOrWhiteSpace(options.AcceptLanguage))
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", options.AcceptLanguage);

        return client;
    }

    private sealed class SafeRedirectHandler(HttpMessageHandler innerHandler, int maxRedirects) : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var current = request;
            var ownedCurrent = false;

            for (var redirects = 0; redirects <= maxRedirects; redirects++)
            {
                var response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is null)
                    return response;

                if (redirects == maxRedirects)
                {
                    if (ownedCurrent) current.Dispose();
                    return response;
                }

                var currentUri = current.RequestUri;
                if (currentUri is null)
                    return response;

                var nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);

                if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                {
                    if (ownedCurrent) current.Dispose();
                    return response;
                }

                var crossOrigin = !SameOrigin(currentUri, nextUri);
                var downgrade = string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(nextUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

                var nextMethod = response.StatusCode switch
                {
                    HttpStatusCode.SeeOther => current.Method == HttpMethod.Head ? HttpMethod.Head : HttpMethod.Get,
                    HttpStatusCode.MovedPermanently or HttpStatusCode.Found when current.Method != HttpMethod.Get && current.Method != HttpMethod.Head => HttpMethod.Get,
                    _ => current.Method,
                };

                var nextRequest = new HttpRequestMessage(nextMethod, nextUri)
                {
                    Version = current.Version,
                    VersionPolicy = current.VersionPolicy,
                };

                foreach (var header in current.Headers)
                {
                    if ((crossOrigin || downgrade) && IsSensitiveHeader(header.Key))
                        continue;
                    if (downgrade && header.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                        continue;
                    nextRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                response.Dispose();
                if (ownedCurrent) current.Dispose();
                current = nextRequest;
                ownedCurrent = true;
            }

            throw new HttpRequestException($"Exceeded maximum automatic redirections ({maxRedirects}).");
        }

        private static bool IsRedirect(HttpStatusCode status) => status is
            HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or
            HttpStatusCode.SeeOther or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect;
    }
}
