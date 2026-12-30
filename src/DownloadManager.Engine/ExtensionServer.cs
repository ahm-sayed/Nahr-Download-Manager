using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownloadManager.Engine;

/// <summary>
/// A tiny HTTP server that listens on localhost for download &amp; media requests from browser extensions.
/// Protocol: POST /add  { "url": "...", "filename": "...", "referrer": "...", "mediaType": "...", "qualities": [...] }
///           GET  /ping → 200 {"status":"ok","app":"Nahr"}
/// </summary>
public sealed class ExtensionServer : IAsyncDisposable
{
    public const int DefaultPort = 36775;

    private readonly HttpListener _listener = new();
    private readonly ILogger _log;
    private readonly ConcurrentQueue<BrowserFallbackItem> _browserFallbacks = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _disposed;

    private sealed record BrowserFallbackItem(string Url, string Host, string? FileName, bool RememberHost);

    /// <summary>Queues an extension-intercepted URL that failed with HTTP 401/403/404/410 so Chrome can download it directly.</summary>
    public void QueueBrowserFallback(string url, string? fileName = null, bool rememberHost = true)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return;

        while (_browserFallbacks.Count >= 32)
            _browserFallbacks.TryDequeue(out _);

        _browserFallbacks.Enqueue(new BrowserFallbackItem(url, uri.Host.ToLowerInvariant(), fileName, rememberHost));
        _log.LogInformation("Queued automatic browser fallback for host={Host} rememberHost={Remember}", uri.Host, rememberHost);
    }

    /// <summary>Raised on a worker thread when a valid download or media request arrives from the browser extension.</summary>
    public event EventHandler<ExtensionDownloadRequest>? DownloadRequested;

    /// <summary>Raised when a second app launch asks the running instance to bring MainWindow to the front.</summary>
    public event EventHandler? ShowMainWindowRequested;

    /// <summary>Raised when a browser extension identifies itself via Origin header or extId query parameter.</summary>
    public event EventHandler<string>? ExtensionOriginObserved;

    /// <summary>Optional desktop name reported by `/show` so a second instance knows whether the running window is on the same desktop.</summary>
    public string? DesktopName { get; set; }

    public int Port { get; }
    public bool IsRunning => _loop is not null && !_loop.IsCompleted;

    public ExtensionServer(int port = DefaultPort, ILogger? logger = null)
    {
        Port = port;
        _log = logger ?? NullLogger.Instance;
    }

    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ExtensionServer));
        if (IsRunning) return;

        _cts?.Dispose();
        _listener.Prefixes.Clear();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _cts = new CancellationTokenSource();
        _loop = AcceptLoopAsync(_cts.Token);
        _log.LogInformation("Extension server started on port {Port}", Port);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _cts?.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
        try { _listener.Close(); } catch { /* release HTTP.SYS handle */ }
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { /* expected */ }
        }
        _cts?.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch when (ct.IsCancellationRequested) { break; }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = Task.Run(() => HandleAsync(ctx), CancellationToken.None);
        }
    }

    private static bool IsAllowedExtensionOrigin(string? origin) =>
        !string.IsNullOrWhiteSpace(origin) &&
        (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
         origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase) ||
         origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase));

    private static bool IsHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var resp = ctx.Response;

            var observedOrigin = req.Headers["Origin"];
            var secFetchSite = req.Headers["Sec-Fetch-Site"];

            // Reject cross-site requests from ordinary web pages so arbitrary websites cannot
            // trigger downloads, hijack window focus, or dequeue private browser fallback URLs.
            if (!string.IsNullOrWhiteSpace(observedOrigin))
            {
                if (!IsAllowedExtensionOrigin(observedOrigin))
                {
                    await WriteJsonAsync(resp, 403, """{"error":"forbidden origin"}""").ConfigureAwait(false);
                    return;
                }
                SetCorsHeaders(resp, observedOrigin);
                if (observedOrigin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
                    ExtensionOriginObserved?.Invoke(this, observedOrigin);
            }
            else if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(resp, 403, """{"error":"forbidden cross-site request"}""").ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(observedOrigin) && req.QueryString["extId"] is { Length: 32 } extId)
            {
                ExtensionOriginObserved?.Invoke(this, extId);
            }

            if (req.HttpMethod == "OPTIONS")
            {
                resp.StatusCode = 204;
                resp.Close();
                return;
            }

            var path = req.Url?.AbsolutePath ?? "";

            if (path == "/ping" && req.HttpMethod == "GET")
            {
                await WriteJsonAsync(resp, 200, """{"status":"ok","app":"Nahr"}""").ConfigureAwait(false);
                return;
            }

            if (path == "/show" && req.HttpMethod == "GET")
            {
                ShowMainWindowRequested?.Invoke(this, EventArgs.Empty);
                var payload = JsonSerializer.Serialize(new
                {
                    status = "shown",
                    pid = Environment.ProcessId,
                    desktop = DesktopName ?? ""
                });
                await WriteJsonAsync(resp, 200, payload).ConfigureAwait(false);
                return;
            }

            if (path == "/fallbacks" && req.HttpMethod == "GET")
            {
                var items = new List<object>();
                while (_browserFallbacks.TryDequeue(out var fb))
                {
                    items.Add(new { url = fb.Url, host = fb.Host, fileName = fb.FileName, rememberHost = fb.RememberHost });
                }
                var payload = JsonSerializer.Serialize(new { items });
                await WriteJsonAsync(resp, 200, payload).ConfigureAwait(false);
                return;
            }

            if ((path == "/add" || path == "/prompt") && req.HttpMethod == "POST")
            {
                await HandleAddAsync(req, resp).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(resp, 404, """{"error":"not found"}""").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Error handling extension request");
            try { ctx.Response.StatusCode = 500; } catch { /* headers may already have been sent */ }
            try { ctx.Response.Close(); } catch { try { ctx.Response.Abort(); } catch { } }
        }
    }

    private const int MaxRequestBodyBytes = 1_000_000;

    private async Task HandleAddAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (req.ContentLength64 > MaxRequestBodyBytes)
        {
            await WriteJsonAsync(resp, 413, """{"error":"request too large"}""").ConfigureAwait(false);
            return;
        }

        string body;
        using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var ms = new MemoryStream())
        {
            var buf = new byte[16384];
            var total = 0;
            try
            {
                int read;
                while ((read = await req.InputStream.ReadAsync(buf.AsMemory(0, buf.Length), timeoutCts.Token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxRequestBodyBytes)
                    {
                        await WriteJsonAsync(resp, 413, """{"error":"request too large"}""").ConfigureAwait(false);
                        return;
                    }
                    ms.Write(buf, 0, read);
                }
            }
            catch (OperationCanceledException)
            {
                await WriteJsonAsync(resp, 408, """{"error":"request timeout"}""").ConfigureAwait(false);
                return;
            }
            body = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        ExtensionDownloadRequest? dlReq;
        try
        {
            dlReq = JsonSerializer.Deserialize<ExtensionDownloadRequest>(body, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch (JsonException)
        {
            await WriteJsonAsync(resp, 400, """{"error":"invalid JSON"}""").ConfigureAwait(false);
            return;
        }

        if (dlReq is null || string.IsNullOrWhiteSpace(dlReq.Url))
        {
            await WriteJsonAsync(resp, 400, """{"error":"url is required"}""").ConfigureAwait(false);
            return;
        }

        if (!Uri.TryCreate(dlReq.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            await WriteJsonAsync(resp, 400, """{"error":"only http/https URLs are supported"}""").ConfigureAwait(false);
            return;
        }

        // Validate auxiliary URLs so non-http(s) schemes can never propagate downstream.
        if (!IsHttpUrl(dlReq.MasterUrl)) dlReq.MasterUrl = null;
        if (!IsHttpUrl(dlReq.SelectedQualityUrl)) dlReq.SelectedQualityUrl = null;
        if (!IsHttpUrl(dlReq.Referrer)) dlReq.Referrer = null;

        // Filter valid HTTP(S) quality candidates if supplied (guarding against null array entries).
        if (dlReq.Qualities is { Count: > 0 })
        {
            var valid = new List<ExtensionMediaOption>(dlReq.Qualities.Count);
            foreach (var q in dlReq.Qualities)
            {
                if (q is null || !IsHttpUrl(q.Url)) continue;
                if (!IsHttpUrl(q.AudioUrl)) q.AudioUrl = null;
                valid.Add(q);
            }
            dlReq.Qualities = valid;
        }

        _log.LogInformation("Extension sent download request: host={Host} mediaType={MediaType}", uri.Host, dlReq.MediaType ?? "file");
        DownloadRequested?.Invoke(this, dlReq);

        await WriteJsonAsync(resp, 200, """{"status":"accepted"}""").ConfigureAwait(false);
    }

    private static void SetCorsHeaders(HttpListenerResponse resp, string allowedOrigin)
    {
        resp.AddHeader("Access-Control-Allow-Origin", allowedOrigin);
        resp.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
        resp.AddHeader("Access-Control-Allow-Headers", "Content-Type");
        resp.AddHeader("Access-Control-Max-Age", "86400");
        resp.AddHeader("Vary", "Origin");
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, string json)
    {
        resp.StatusCode = status;
        resp.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(json);
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.Close();
    }
}

/// <summary>One detected media stream/quality candidate sent from a webpage video/audio element.</summary>
public sealed class ExtensionMediaOption
{
    public string Label { get; set; } = "";
    public string Url { get; set; } = "";
    public string? AudioUrl { get; set; }
    public string? Extension { get; set; }
    public long? FileSize { get; set; }
    public int? Height { get; set; }
    public long? Bandwidth { get; set; }
}

/// <summary>Download or media request received from a browser extension.</summary>
public sealed class ExtensionDownloadRequest
{
    public string Url { get; set; } = "";
    public string? MasterUrl { get; set; }
    public string? SelectedQualityUrl { get; set; }
    public string? PreferredQualityKey { get; set; }
    public string? Filename { get; set; }
    public string? PageTitle { get; set; }
    public string? PageUrl { get; set; }
    public string? Referrer { get; set; }
    public string? Origin { get; set; }
    public string? UserAgent { get; set; }
    /// <summary>Browser session Cookie header forwarded in-memory for authenticated downloads; never persisted or logged.</summary>
    public string? Cookies { get; set; }
    public string? MimeType { get; set; }
    public long? FileSize { get; set; }
    public bool PreferAudio { get; set; }
    /// <summary>True when this request came from intercepting a browser download (eligible for automatic HTTP 403 browser fallback).</summary>
    public bool FromBrowserInterception { get; set; }
    /// <summary>"youtube", "playlist", "ytdlp", "hls", "video", "audio", or "file".</summary>
    public string? MediaType { get; set; }
    /// <summary>Optional multiple quality/source URLs detected on a webpage &lt;video&gt; or &lt;audio&gt; player.</summary>
    public List<ExtensionMediaOption>? Qualities { get; set; }
}
