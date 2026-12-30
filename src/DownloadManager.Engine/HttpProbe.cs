using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.IO;
using DownloadManager.Core.Abstractions;
using DownloadManager.Core.Models;
using DownloadManager.Core.Security;

namespace DownloadManager.Engine;

public sealed record ProbeResult(
    Uri FinalUri,
    long? ContentLength,
    bool SupportsRanges,
    string? ETag,
    string? LastModified,
    string? FileName,
    string? ContentType);

public static class HttpProbe
{
    /// <summary>
    /// Probes a URL for size, filename, validators, and byte-range support.
    /// Standard RFC 9110 servers ignore Range on HEAD and return 200 OK with Accept-Ranges: bytes,
    /// so unless HEAD returns 206, 416 */0, or 200 with Accept-Ranges: none, we verify ranges using
    /// GET Range: bytes=0-0 (and fall back to plain GET if Range is rejected).
    /// </summary>
    public static async Task<ProbeResult> ProbeAsync(HttpClient http, Uri uri, TimeSpan headersTimeout, CancellationToken ct, DownloadItem? item = null)
    {
        // Signed/tokenized URLs (e.g. Silverchair ?token=, S3/CloudFront ?X-Amz-Signature=) are often
        // signed strictly for GET and reject HEAD with 403/404 or consume single-use tokens on HEAD.
        if (!HasSignedQueryToken(uri))
        {
            using var probeResult = await ProbeOnceAsync(http, uri, HttpMethod.Head, headersTimeout, ct, item, sendRange: true).ConfigureAwait(false);

            if (probeResult.StatusCode == HttpStatusCode.PartialContent)
                return BuildResult(probeResult, uri);

            if (probeResult.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
                probeResult.Content.Headers.ContentRange?.Length == 0)
                return BuildResult(probeResult, uri);

            // Only trust HEAD 2xx as "no ranges" when the server explicitly advertises Accept-Ranges: none
            // or returns an HTML page (avoiding an unnecessary GET probe for non-ranged HTML responses).
            if (probeResult.IsSuccessStatusCode)
            {
                var explicitlyNoRanges = probeResult.Headers.AcceptRanges.Any(v =>
                    string.Equals(v, "none", StringComparison.OrdinalIgnoreCase));
                var ctMedia = probeResult.Content.Headers.ContentType?.MediaType;
                var isHtml = ctMedia is not null &&
                    (ctMedia.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                     ctMedia.StartsWith("application/xhtml", StringComparison.OrdinalIgnoreCase));

                if (explicitlyNoRanges || isHtml)
                    return BuildResult(probeResult, uri);
                // Otherwise (standard RFC 9110 200 OK on HEAD with Accept-Ranges: bytes or absent),
                // fall through to GET Range: 0-0 to verify real 206 Partial Content support.
            }
            else if (probeResult.StatusCode is not (HttpStatusCode.Forbidden
                or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
                or HttpStatusCode.BadRequest or HttpStatusCode.RequestedRangeNotSatisfiable))
            {
                // Transient 429/5xx or permanent 404 propagate directly without double-hitting.
                return BuildResult(probeResult, uri);
            }
        }

        // Fallback 1 (or primary for signed URLs / standard RFC 9110 HEAD 200): GET with Range: 0-0
        using var fallback = await ProbeOnceAsync(http, uri, HttpMethod.Get, headersTimeout, ct, item, sendRange: true).ConfigureAwait(false);
        if (fallback.IsSuccessStatusCode)
        {
            return BuildResult(fallback, uri);
        }

        // Genuine 0-byte file: 416 with Content-Range: bytes */0 — no need for a plain GET fallback.
        if (fallback.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
            fallback.Content.Headers.ContentRange?.Length == 0)
        {
            return BuildResult(fallback, uri);
        }

        // Fallback 2: Plain GET without Range header (some PDF/journal portals reject Range: 0-0 with 400/403/405/416)
        if (fallback.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            using var plainGet = await ProbeOnceAsync(http, uri, HttpMethod.Get, headersTimeout, ct, item, sendRange: false).ConfigureAwait(false);
            return BuildResult(plainGet, uri);
        }

        return BuildResult(fallback, uri);
    }

    private static bool HasSignedQueryToken(Uri uri)
    {
        var q = uri.Query;
        if (string.IsNullOrEmpty(q)) return false;
        return q.Contains("token=", StringComparison.OrdinalIgnoreCase)
            || q.Contains("signature=", StringComparison.OrdinalIgnoreCase)
            || q.Contains("sig=", StringComparison.OrdinalIgnoreCase)
            || q.Contains("expires=", StringComparison.OrdinalIgnoreCase)
            || q.Contains("auth=", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<HttpResponseMessage> ProbeOnceAsync(
        HttpClient http, Uri uri, HttpMethod method, TimeSpan headersTimeout, CancellationToken ct, DownloadItem? item, bool sendRange)
    {
        using var req = new HttpRequestMessage(method, uri);
        ApplyHeaders(req, item, uri);
        if (sendRange)
            req.Headers.Range = new RangeHeaderValue(0, 0);
        // Always enforce identity encoding even if ExtraHeaders supplied Accept-Encoding.
        req.Headers.AcceptEncoding.Clear();
        req.Headers.AcceptEncoding.ParseAdd("identity");

        return await SendForHeadersAsync(http, req, headersTimeout, ct).ConfigureAwait(false);
    }

    private static void ApplyHeaders(HttpRequestMessage req, DownloadItem? item, Uri uri)
    {
        if (item is null) return;

        // Per-download User-Agent
        if (!string.IsNullOrWhiteSpace(item.UserAgent))
        {
            req.Headers.UserAgent.Clear();
            req.Headers.TryAddWithoutValidation("User-Agent", item.UserAgent);
        }

        // Referer: only an explicit value supplied by the user (or later by a browser extension).
        // Never derived or guessed — deriving one to satisfy a site's referer check would be circumvention.
        if (!string.IsNullOrWhiteSpace(item.Referer))
        {
            try
            {
                req.Headers.Referrer = new Uri(item.Referer);
            }
            catch { /* malformed referer, ignore */ }
        }

        // Per-download Accept
        if (!string.IsNullOrWhiteSpace(item.Accept))
        {
            req.Headers.Accept.Clear();
            req.Headers.TryAddWithoutValidation("Accept", item.Accept);
        }

        // Per-download Accept-Language
        if (!string.IsNullOrWhiteSpace(item.AcceptLanguage))
        {
            req.Headers.AcceptLanguage.Clear();
            req.Headers.TryAddWithoutValidation("Accept-Language", item.AcceptLanguage);
        }

        // Extra headers (never send persisted "[redacted]" placeholders over the wire)
        if (item.ExtraHeaders is { Count: > 0 })
        {
            foreach (var kvp in item.ExtraHeaders)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) ||
                    string.Equals(kvp.Value, HeaderSanitiser.Redacted, StringComparison.Ordinal))
                    continue;
                if (req.Headers.Contains(kvp.Key))
                {
                    req.Headers.Remove(kvp.Key);
                }
                req.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
            }
        }
    }

    private static ProbeResult BuildResult(HttpResponseMessage resp, Uri originalUri)
    {
        var finalUri = resp.RequestMessage?.RequestUri ?? originalUri;
        var etag = resp.Headers.ETag?.ToString();
        var lastModified = FormatLastModified(resp);
        var contentType = resp.Content.Headers.ContentType?.MediaType;
        var name = FileNameFrom(resp, finalUri);
        var cr = resp.Content.Headers.ContentRange;

        switch (resp.StatusCode)
        {
            case HttpStatusCode.PartialContent:
                if (cr is { From: 0, To: 0, Length: > 0 })
                    return new ProbeResult(finalUri, cr.Length, true, etag, lastModified, name, contentType);
                // 206 but malformed: do not trust ranges, and the length is unknown.
                return new ProbeResult(finalUri, null, false, etag, lastModified, name, contentType);

            case HttpStatusCode.RequestedRangeNotSatisfiable when cr?.Length == 0:
                return new ProbeResult(finalUri, 0, false, etag, lastModified, name, contentType);

            case >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices:
                return new ProbeResult(finalUri, resp.Content.Headers.ContentLength, false, etag, lastModified, name, contentType);

            default:
                throw new DownloadHttpException(resp.StatusCode, RetryAfterOf(resp));
        }
    }

    internal static async Task<HttpResponseMessage> SendForHeadersAsync(
        HttpClient http, HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for the server's response.");
        }
    }

    internal static string? FormatLastModified(HttpResponseMessage resp) =>
        resp.Content.Headers.LastModified?.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);

    internal static TimeSpan? RetryAfterOf(HttpResponseMessage resp)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra is null) return null;
        if (ra.Delta is { } delta) return delta;
        return ra.Date is { } date ? date - DateTimeOffset.UtcNow : null;
    }

    internal static string? FileNameFrom(HttpResponseMessage resp, Uri uri)
    {
        var cd = resp.Content.Headers.ContentDisposition;
        var name = (cd?.FileNameStar ?? cd?.FileName)?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(name)) return name;
        var uriName = FileNameFromUri(uri);
        var contentType = resp.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(uriName) && !Path.HasExtension(uriName) && !string.IsNullOrWhiteSpace(contentType))
        {
            var inferred = AddInferredExtension(uriName, contentType);
            if (inferred != uriName) return inferred;
        }
        return uriName;
    }

    public static string? FileNameFromUri(Uri uri)
    {
        var seg = uri.Segments.Length > 0 ? uri.Segments[^1] : "";
        seg = seg.TrimEnd('/');
        return string.IsNullOrEmpty(seg) ? null : Uri.UnescapeDataString(seg);
    }

    /// <summary>
    /// Appends an extension to a filename based on Content-Type when the filename has no extension.
    /// </summary>
    public static string AddInferredExtension(string fileName, string? contentType)
    {
        if (Path.GetExtension(fileName).Length > 0) return fileName; // already has extension
        if (string.IsNullOrWhiteSpace(contentType)) return fileName;

        var mediaType = contentType.Split(';')[0].Trim().ToLowerInvariant();
        var ext = mediaType switch
        {
            "text/html" => ".html",
            "application/xhtml+xml" => ".html",
            "video/mp4" => ".mp4",
            "video/x-matroska" => ".mkv",
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            "video/x-msvideo" => ".avi",
            "video/x-ms-wmv" => ".wmv",
            "video/x-flv" => ".flv",
            "application/zip" => ".zip",
            "application/x-rar-compressed" => ".rar",
            "application/x-7z-compressed" => ".7z",
            "application/gzip" => ".gz",
            "application/x-tar" => ".tar",
            "application/x-bzip2" => ".bz2",
            "application/x-xz" => ".xz",
            "application/pdf" => ".pdf",
            "application/msword" => ".doc",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
            "application/vnd.ms-excel" => ".xls",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
            "application/vnd.ms-powerpoint" => ".ppt",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation" => ".pptx",
            "audio/mpeg" => ".mp3",
            "audio/wav" => ".wav",
            "audio/flac" => ".flac",
            "audio/aac" => ".aac",
            "audio/ogg" => ".ogg",
            "audio/mp4" => ".m4a",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/svg+xml" => ".svg",
            "image/tiff" => ".tiff",
            "image/heic" => ".heic",
            "application/x-msdownload" => ".exe",
            "application/octet-stream" => ".bin",
            _ => null
        };
        return ext is null ? fileName : fileName + ext;
    }
}
