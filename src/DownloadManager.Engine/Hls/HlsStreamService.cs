using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DownloadManager.Core.Models;

namespace DownloadManager.Engine.Hls;

public sealed record HlsVariant(
    string Label,
    string Url,
    int? Height,
    int? Width,
    long? Bandwidth,
    string? AudioUrl = null);

public sealed record HlsInitMap(
    string Url,
    string? KeyUrl,
    byte[]? ExplicitIv,
    long? ByteRangeStart = null,
    long? ByteRangeEnd = null);

public sealed record HlsSegment(
    long Index,
    string Url,
    double DurationSeconds,
    string? KeyUrl,
    byte[]? ExplicitIv,
    long? ByteRangeStart = null,
    long? ByteRangeEnd = null,
    HlsInitMap? InitMap = null);

/// <summary>
/// Parses HLS (.m3u8 / #EXTM3U) master &amp; media playlists (including disguised extension URLs on streaming CDNs),
/// downloads segments in parallel with AES-128 and BYTERANGE support, and remuxes into a playable .mp4 via ffmpeg.
/// </summary>
public static class HlsStreamService
{
    private const int MaxPlaylistBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private static readonly Regex AttrRegex = new(@"([A-Z0-9\-]+)=(?:""([^""]*)""|([^,\s]*))", RegexOptions.Compiled);
    private static readonly Regex UrlResolutionTokenRegex = new(
        @"(?<=[\/_\-\.\?=])(2160|1440|1080|720|576|540|480|360|240)(p)?(?=[\/_\-\.\?&]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NonPlaylistBinaryExtRegex = new(
        @"\.(mp4|m4v|mkv|webm|mov|avi|ts|m4s|mp3|m4a|aac|ogg|wav|flac|zip|rar|7z|gz|tar|pdf|exe|msi|iso|jpe?g|png|gif|webp|svg|vtt|srt)(\?|#|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly int[] StandardHeights = [2160, 1440, 1080, 720, 480, 360];

    public static bool LooksLikeHlsUrl(string? url, string? mediaType = null)
    {
        if (string.Equals(mediaType, "hls", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (Regex.IsMatch(url, @"\.m3u8(\?|#|$)", RegexOptions.IgnoreCase) ||
            url.Contains(".m3u8?", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase))
            return true;
        // Only treat generic /hls/ paths as HLS manifests when they do not point to a known non-playlist binary file.
        return url.Contains("/hls/", StringComparison.OrdinalIgnoreCase) && !NonPlaylistBinaryExtRegex.IsMatch(url);
    }

    private static Match? SelectResolutionTokenMatch(string text)
    {
        var matches = UrlResolutionTokenRegex.Matches(text);
        if (matches.Count == 0) return null;
        // Prefer the last match with an explicit 'p' suffix (e.g. "1080p"); otherwise use the last resolution segment.
        Match? explicitP = null;
        foreach (Match m in matches)
        {
            if (m.Groups[2].Success) explicitP = m;
        }
        return explicitP ?? matches[^1];
    }

    /// <summary>
    /// Extracts a video resolution height (e.g. 1080, 720, 480, 360) from a URL or label when present
    /// (such as ".../2/1080p/playlist.m3u8" or ".../video_720p.m3u8").
    /// </summary>
    public static int? TryExtractHeightFromUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = SelectResolutionTokenMatch(text);
        return match is not null && int.TryParse(match.Groups[1].Value, out var h) ? h : null;
    }

    public static string FormatResolutionHead(int height)
    {
        var badge = height switch
        {
            >= 2160 => " 4K",
            >= 1440 => " 2K",
            1080 => " Full HD",
            720 => " HD",
            _ => "",
        };
        return $"{height}p{badge}";
    }

    /// <summary>
    /// Fetches an HLS URL and checks if it is a master playlist (multiple resolutions) or a single media playlist.
    /// If it is a single-resolution media playlist whose URL contains a resolution token (e.g. "/1080p/playlist.m3u8"),
    /// automatically probes parent master playlist candidates and sibling resolution URLs (1080p/720p/480p/360p) in parallel.
    /// </summary>
    public static async Task<IReadOnlyList<HlsVariant>> ProbeVariantsAsync(
        HttpClient http,
        string url,
        string? referer,
        string? origin,
        string? userAgent,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var originUri = Uri.TryCreate(url, UriKind.Absolute, out var ou) ? ou : null;
        var (text, finalUri) = await FetchTextAsync(http, url, referer, origin, userAgent, ct, extraHeaders, originUri).ConfigureAwait(false);
        if (!text.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            return [];

        if (text.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
        {
            return ParseMasterVariants(text, finalUri);
        }

        // Single-stream media playlist — extract resolution from URL and estimate duration
        var totalSec = EstimateTotalDuration(text);
        var durText = totalSec > 60 ? $" · {(int)(totalSec / 60)} min" : "";
        var detectedHeight = TryExtractHeightFromUrl(finalUri.AbsoluteUri) ?? TryExtractHeightFromUrl(url);
        var selfHead = detectedHeight is > 0 ? FormatResolutionHead(detectedHeight.Value) : "Full Stream";
        var selfVariant = new HlsVariant($"{selfHead} (MP4{durText})", finalUri.AbsoluteUri, detectedHeight, null, null);

        // If the URL has a resolution token (like ".../2/1080p/playlist.m3u8"), discover parent master or sibling qualities!
        var discovered = await TryDiscoverSiblingOrParentVariantsAsync(
            http, finalUri, detectedHeight, durText, referer, origin, userAgent, ct, extraHeaders, originUri).ConfigureAwait(false);
        if (discovered.Count > 1)
            return discovered;

        return [selfVariant];
    }

    private static bool TryResolveHttpUri(Uri baseUri, string relativeOrAbsolute, out Uri? resolved)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute)) return false;
        if (!Uri.TryCreate(baseUri, relativeOrAbsolute.Trim(), out var candidate)) return false;
        if (candidate.Scheme != Uri.UriSchemeHttp && candidate.Scheme != Uri.UriSchemeHttps) return false;
        resolved = candidate;
        return true;
    }

    private static IReadOnlyList<HlsVariant> ParseMasterVariants(string text, Uri finalUri)
    {
        text = text.TrimStart('\uFEFF');
        // Parse #EXT-X-MEDIA:TYPE=AUDIO groups if any
        var audioGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimStart('\uFEFF');
            if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase)) continue;
            var attrs = ParseAttributes(line["#EXT-X-MEDIA:".Length..]);
            if (attrs.TryGetValue("TYPE", out var mtype) && string.Equals(mtype, "AUDIO", StringComparison.OrdinalIgnoreCase) &&
                attrs.TryGetValue("GROUP-ID", out var gid) && attrs.TryGetValue("URI", out var auri) &&
                TryResolveHttpUri(finalUri, auri, out var resolvedAudio))
            {
                if (!audioGroups.ContainsKey(gid) || (attrs.TryGetValue("DEFAULT", out var def) && string.Equals(def, "YES", StringComparison.OrdinalIgnoreCase)))
                {
                    audioGroups[gid] = resolvedAudio!.AbsoluteUri;
                }
            }
        }

        var variants = new List<HlsVariant>();
        for (var i = 0; i < lines.Length - 1; i++)
        {
            var line = lines[i].TrimStart('\uFEFF');
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase)) continue;

            var attrs = ParseAttributes(line["#EXT-X-STREAM-INF:".Length..]);
            int? width = null, height = null;
            if (attrs.TryGetValue("RESOLUTION", out var res))
            {
                var parts = res.Split('x', 'X');
                if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) && w > 0 && h > 0)
                {
                    width = w;
                    // For portrait HLS streams (e.g. 1080x1920), use the shorter dimension as resolutionP.
                    height = Math.Min(w, h);
                }
            }

            long? bw = attrs.TryGetValue("BANDWIDTH", out var bws) && long.TryParse(bws, out var bval) ? bval : null;
            string? audioUrl = attrs.TryGetValue("AUDIO", out var audioGroup) && audioGroups.TryGetValue(audioGroup, out var au) ? au : null;

            // Next non-comment line is the variant URI; abort if another #EXT-X-STREAM-INF appears before a URI.
            string? nextUri = null;
            for (var j = i + 1; j < lines.Length; j++)
            {
                var candidateLine = lines[j].TrimStart('\uFEFF');
                if (candidateLine.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                {
                    i = j - 1;
                    break;
                }
                if (!candidateLine.StartsWith('#'))
                {
                    nextUri = candidateLine;
                    i = j;
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(nextUri) || !TryResolveHttpUri(finalUri, nextUri, out var resolvedUri)) continue;

            var resolved = resolvedUri!.AbsoluteUri;
            height ??= TryExtractHeightFromUrl(attrs.GetValueOrDefault("NAME")) ?? TryExtractHeightFromUrl(resolved);
            var label = BuildVariantLabel(height, bw, attrs.GetValueOrDefault("NAME"));
            variants.Add(new HlsVariant(label, resolved, height, width, bw, audioUrl));
        }

        // Deduplicate by height (keep highest bandwidth per resolution) and sort descending
        var deduped = variants
            .Select((v, idx) => (Variant: v, Key: v.Height.HasValue ? (long)v.Height.Value : -(idx + 1L)))
            .GroupBy(x => x.Key)
            .Select(g => g.OrderByDescending(x => x.Variant.Bandwidth ?? 0).First().Variant)
            .OrderByDescending(v => v.Height ?? 0)
            .ThenByDescending(v => v.Bandwidth ?? 0)
            .ToList();

        return deduped.Count > 0 ? deduped : [new HlsVariant("Best Stream (MP4)", finalUri.AbsoluteUri, null, null, null)];
    }

    private static async Task<IReadOnlyList<HlsVariant>> TryDiscoverSiblingOrParentVariantsAsync(
        HttpClient http,
        Uri singleVariantUri,
        int? selfHeight,
        string durText,
        string? referer,
        string? origin,
        string? userAgent,
        CancellationToken outerCt,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        Uri? originUri = null)
    {
        var abs = singleVariantUri.AbsoluteUri;
        // Restrict token matching to the URL path (never query parameters like ?id=720).
        var pathPart = singleVariantUri.GetLeftPart(UriPartial.Path);
        var tokenMatch = SelectResolutionTokenMatch(pathPart);
        if (tokenMatch is null || selfHeight is null) return [];

        var hasPSuffix = tokenMatch.Groups[2].Success;
        // Avoid probing unrelated numeric path IDs when the URL lacks an explicit 'p' suffix and has signed query tokens.
        var query = singleVariantUri.Query;
        var hasSignedQuery = !string.IsNullOrEmpty(query) &&
            (query.Contains("token=", StringComparison.OrdinalIgnoreCase) ||
             query.Contains("sig=", StringComparison.OrdinalIgnoreCase) ||
             query.Contains("signature=", StringComparison.OrdinalIgnoreCase) ||
             query.Contains("expires=", StringComparison.OrdinalIgnoreCase) ||
             query.Contains("hdnts=", StringComparison.OrdinalIgnoreCase));
        if (hasSignedQuery && !hasPSuffix) return [];

        // 1. Check if a parent master.m3u8 / playlist.m3u8 exists right above the resolution folder (in parallel)
        var beforeToken = pathPart[..tokenMatch.Index];
        var lastSlash = beforeToken.LastIndexOf('/');
        if (lastSlash > 8)
        {
            using var parentCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            parentCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
            var parentBase = beforeToken[..(lastSlash + 1)];
            var masterTasks = new[] { "master.m3u8", "playlist.m3u8", "index.m3u8" }
                .Select(name => parentBase + name + query)
                .Where(c => !string.Equals(c, abs, StringComparison.OrdinalIgnoreCase))
                .Select(async candidateMaster =>
                {
                    try
                    {
                        var (mText, mUri) = await FetchTextAsync(http, candidateMaster, referer, origin, userAgent, parentCts.Token, extraHeaders, originUri).ConfigureAwait(false);
                        if (mText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                        {
                            var parsed = ParseMasterVariants(mText, mUri);
                            if (parsed.Count > 1) return parsed;
                        }
                    }
                    catch (OperationCanceledException) when (outerCt.IsCancellationRequested) { throw; }
                    catch { /* try next */ }
                    return null;
                });

            var masterResults = await Task.WhenAll(masterTasks).ConfigureAwait(false);
            var foundMaster = masterResults.FirstOrDefault(r => r is { Count: > 1 });
            if (foundMaster is not null) return foundMaster;
        }

        outerCt.ThrowIfCancellationRequested();

        // 2. Probe sibling resolution URLs in parallel (e.g. substituting "1080p" -> "2160p", "1440p", "720p", "480p", "360p")
        using var siblingCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        siblingCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
        var selfVariant = new HlsVariant($"{FormatResolutionHead(selfHeight.Value)} (MP4{durText})", abs, selfHeight, null, null);
        var tasks = StandardHeights
            .Where(h => h != selfHeight.Value)
            .Select(async h =>
            {
                var replacement = hasPSuffix ? $"{h}p" : $"{h}";
                var siblingUrl = pathPart[..tokenMatch.Index] + replacement + pathPart[(tokenMatch.Index + tokenMatch.Length)..] + query;
                try
                {
                    var (sText, sUri) = await FetchTextAsync(http, siblingUrl, referer, origin, userAgent, siblingCts.Token, extraHeaders, originUri).ConfigureAwait(false);
                    if (sText.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase) &&
                        sText.Contains("#EXTINF", StringComparison.OrdinalIgnoreCase))
                    {
                        return new HlsVariant($"{FormatResolutionHead(h)} (MP4{durText})", sUri.AbsoluteUri, h, null, null);
                    }
                }
                catch (OperationCanceledException) when (outerCt.IsCancellationRequested) { throw; }
                catch { /* sibling height not available on CDN */ }
                return null;
            });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var all = results.Where(v => v is not null).Cast<HlsVariant>().Append(selfVariant)
            .OrderByDescending(v => v.Height ?? 0)
            .ToList();
        return all;
    }

    /// <summary>
    /// Downloads all segments of an HLS variant playlist in parallel using <paramref name="connections"/> workers,
    /// reports live byte/percent/speed/ETA progress via <paramref name="onProgress"/>, and remuxes into <paramref name="outputMp4Path"/>.
    /// </summary>
    public static async Task DownloadHlsToMp4Async(
        HttpClient http,
        string playlistUrl,
        string outputMp4Path,
        int connections,
        string? referer,
        string? origin,
        string? userAgent,
        string? companionAudioPlaylistUrl,
        string? ffmpegPath,
        Action<long, long, double, TimeSpan?, IReadOnlyList<SegmentInfo>> onProgress,
        CancellationToken ct,
        bool audioOnly = false,
        string audioExt = "mp3",
        int audioBitrateKbps = 192,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        BandwidthThrottle? throttle = null)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "nahr-hls-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(workDir);
        var originUri = Uri.TryCreate(playlistUrl, UriKind.Absolute, out var ou) ? ou : null;

        try
        {
            // Resolve master playlist once so we never double-fetch signed URLs and never lose companion audio.
            string? prefetchedText = null;
            Uri? prefetchedBaseUri = null;
            var effectiveVideoUrl = playlistUrl;
            var effectiveAudioUrl = companionAudioPlaylistUrl;

            if (string.IsNullOrWhiteSpace(effectiveAudioUrl))
            {
                var (initialText, initialBase) = await FetchTextAsync(http, playlistUrl, referer, origin, userAgent, ct, extraHeaders, originUri).ConfigureAwait(false);
                if (!initialText.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("URL did not return a valid HLS (#EXTM3U) playlist.");

                if (initialText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                {
                    var variants = ParseMasterVariants(initialText, initialBase);
                    if (variants.Count == 0)
                        throw new InvalidOperationException("No playable HLS variants found in master playlist.");
                    effectiveVideoUrl = variants[0].Url;
                    effectiveAudioUrl = variants[0].AudioUrl;
                }
                else
                {
                    prefetchedText = initialText;
                    prefetchedBaseUri = initialBase;
                }
            }

            var primarySourceUrl = audioOnly && !string.IsNullOrWhiteSpace(effectiveAudioUrl)
                ? effectiveAudioUrl!
                : effectiveVideoUrl;
            var usePrefetched = prefetchedText is not null && string.Equals(primarySourceUrl, playlistUrl, StringComparison.Ordinal);

            var rawVideoPath = Path.Combine(workDir, "video.stream");
            long videoBytesCompleted = 0;
            await DownloadMediaPlaylistToFileAsync(
                http, primarySourceUrl, rawVideoPath, connections, referer, origin, userAgent,
                (done, est, spd, eta, segs) =>
                {
                    videoBytesCompleted = done;
                    onProgress(done, est, spd, eta, segs);
                },
                ct, extraHeaders, originUri, throttle,
                usePrefetched ? prefetchedText : null,
                usePrefetched ? prefetchedBaseUri : null).ConfigureAwait(false);

            string? rawAudioPath = null;
            if (!audioOnly && !string.IsNullOrWhiteSpace(effectiveAudioUrl))
            {
                rawAudioPath = Path.Combine(workDir, "audio.stream");
                await DownloadMediaPlaylistToFileAsync(
                    http, effectiveAudioUrl!, rawAudioPath, Math.Max(2, connections / 2), referer, origin, userAgent,
                    (audioDone, audioEst, spd, eta, segs) =>
                    {
                        onProgress(videoBytesCompleted + audioDone, videoBytesCompleted + audioEst, spd, eta, segs);
                    },
                    ct, extraHeaders, originUri, throttle).ConfigureAwait(false);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outputMp4Path)!);

            var hasFfmpeg = !string.IsNullOrWhiteSpace(ffmpegPath) && File.Exists(ffmpegPath);
            if (hasFfmpeg)
            {
                var cleanAudioExt = audioExt.TrimStart('.').ToLowerInvariant();
                var remuxExt = audioOnly ? (cleanAudioExt is "m4a" ? "m4a" : "mp3") : "mp4";
                var mergedTemp = $"{outputMp4Path}.remux.{remuxExt}";
                try
                {
                    if (audioOnly)
                    {
                        var br = audioBitrateKbps > 0 ? audioBitrateKbps : 192;
                        var audioArgs = remuxExt == "m4a"
                            ? new List<string> { "-y", "-loglevel", "error", "-i", rawVideoPath, "-vn", "-c:a", "aac", "-b:a", $"{br}k", "-movflags", "+faststart", mergedTemp }
                            : new List<string> { "-y", "-loglevel", "error", "-i", rawVideoPath, "-vn", "-c:a", "libmp3lame", "-b:a", $"{br}k", mergedTemp };

                        var audioOk = await TryRunFfmpegAsync(ffmpegPath!, audioArgs, ct).ConfigureAwait(false);
                        if (audioOk && File.Exists(mergedTemp) && new FileInfo(mergedTemp).Length > 0)
                        {
                            File.Move(mergedTemp, outputMp4Path, overwrite: true);
                            return;
                        }
                        throw new InvalidOperationException($"ffmpeg failed to extract {remuxExt.ToUpperInvariant()} audio from the HLS stream.");
                    }
                    else
                    {
                        var hasCompanionAudio = rawAudioPath is not null && File.Exists(rawAudioPath) && new FileInfo(rawAudioPath).Length > 0;
                        bool ok;
                        if (hasCompanionAudio)
                        {
                            // Try lossless stream-copy mux first with explicit stream mapping.
                            var copyArgs = new List<string>
                            {
                                "-y", "-loglevel", "error",
                                "-i", rawVideoPath, "-i", rawAudioPath!,
                                "-map", "0:v:0", "-map", "1:a:0",
                                "-c", "copy", "-bsf:a", "aac_adtstoasc",
                                "-movflags", "+faststart", mergedTemp
                            };
                            ok = await TryRunFfmpegAsync(ffmpegPath!, copyArgs, ct).ConfigureAwait(false);
                            if (!ok)
                            {
                                // Fallback: copy video, re-encode audio to 192k AAC with explicit stream mapping.
                                var aacArgs = new List<string>
                                {
                                    "-y", "-loglevel", "error",
                                    "-i", rawVideoPath, "-i", rawAudioPath!,
                                    "-map", "0:v:0", "-map", "1:a:0",
                                    "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
                                    "-movflags", "+faststart", mergedTemp
                                };
                                ok = await TryRunFfmpegAsync(ffmpegPath!, aacArgs, ct).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            var args = new List<string> { "-y", "-loglevel", "error", "-i", rawVideoPath, "-c", "copy", "-bsf:a", "aac_adtstoasc", "-movflags", "+faststart", mergedTemp };
                            ok = await TryRunFfmpegAsync(ffmpegPath!, args, ct).ConfigureAwait(false);
                            if (!ok)
                            {
                                var fallbackArgs = new List<string> { "-y", "-loglevel", "error", "-i", rawVideoPath, "-c", "copy", "-movflags", "+faststart", mergedTemp };
                                ok = await TryRunFfmpegAsync(ffmpegPath!, fallbackArgs, ct).ConfigureAwait(false);
                            }
                        }

                        if (ok && File.Exists(mergedTemp) && new FileInfo(mergedTemp).Length > 0)
                        {
                            File.Move(mergedTemp, outputMp4Path, overwrite: true);
                            return;
                        }
                        if (hasCompanionAudio)
                            throw new InvalidOperationException("ffmpeg failed to mux separate HLS video and audio streams.");
                    }
                }
                finally
                {
                    try { if (File.Exists(mergedTemp)) File.Delete(mergedTemp); } catch { }
                }
            }
            else if (audioOnly)
            {
                throw new InvalidOperationException("ffmpeg is required to extract audio from an HLS stream.");
            }
            else if (rawAudioPath is not null)
            {
                throw new InvalidOperationException("ffmpeg is required to mux separate HLS video and audio streams.");
            }

            // Single muxed stream fallback when ffmpeg is unavailable
            File.Move(rawVideoPath, outputMp4Path, overwrite: true);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static async Task DownloadMediaPlaylistToFileAsync(
        HttpClient http,
        string playlistUrl,
        string outputStreamPath,
        int connections,
        string? referer,
        string? origin,
        string? userAgent,
        Action<long, long, double, TimeSpan?, IReadOnlyList<SegmentInfo>>? onProgress,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        Uri? originUri = null,
        BandwidthThrottle? throttle = null,
        string? prefetchedText = null,
        Uri? prefetchedBaseUri = null)
    {
        string text;
        Uri baseUri;
        if (prefetchedText is not null && prefetchedBaseUri is not null)
        {
            text = prefetchedText;
            baseUri = prefetchedBaseUri;
        }
        else
        {
            (text, baseUri) = await FetchTextAsync(http, playlistUrl, referer, origin, userAgent, ct, extraHeaders, originUri).ConfigureAwait(false);
        }

        if (!text.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("URL did not return a valid HLS (#EXTM3U) playlist.");

        // If caller passed a master playlist directly, pick the best variant from the already-fetched text
        if (text.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
        {
            var variants = ParseMasterVariants(text, baseUri);
            if (variants.Count == 0) throw new InvalidOperationException("No playable HLS variants found in master playlist.");
            (text, baseUri) = await FetchTextAsync(http, variants[0].Url, referer, origin, userAgent, ct, extraHeaders, originUri).ConfigureAwait(false);
            if (!text.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Variant URL did not return a valid HLS (#EXTM3U) playlist.");
        }

        var (mediaSequence, segments) = ParseMediaSegments(text, baseUri);
        if (segments.Count == 0)
            throw new InvalidOperationException("HLS playlist contained zero media segments.");

        var segDir = outputStreamPath + ".parts";
        Directory.CreateDirectory(segDir);

        var keyCache = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        async ValueTask<byte[]> GetKeyAsync(string kUrl, CancellationToken token)
        {
            if (keyCache.TryGetValue(kUrl, out var cached)) return cached;
            var bytes = await FetchBytesAsync(http, kUrl, referer, origin, userAgent, token, extraHeaders, originUri).ConfigureAwait(false);
            if (bytes.Length != 16)
                throw new InvalidDataException($"HLS AES-128 key must be 16 bytes (received {bytes.Length} bytes).");
            keyCache[kUrl] = bytes;
            return bytes;
        }

        // Fetch any distinct #EXT-X-MAP init sections (preserving per-discontinuity maps in order).
        var initMapBytes = new Dictionary<HlsInitMap, byte[]>();
        long totalInitBytes = 0;
        foreach (var seg in segments)
        {
            if (seg.InitMap is { } map && !initMapBytes.ContainsKey(map))
            {
                var rawInit = await FetchBytesAsync(http, map.Url, referer, origin, userAgent, ct, extraHeaders, originUri, map.ByteRangeStart, map.ByteRangeEnd).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(map.KeyUrl))
                {
                    var k = await GetKeyAsync(map.KeyUrl!, ct).ConfigureAwait(false);
                    rawInit = DecryptAes128(rawInit, k, map.ExplicitIv, mediaSequence);
                }
                initMapBytes[map] = rawInit;
                totalInitBytes += rawInit.Length;
            }
        }

        var workerCount = Math.Clamp(connections, 1, Math.Min(32, segments.Count));
        var meter = new SpeedMeter();
        meter.Start();

        long downloadedBytes = totalInitBytes;
        long completedSegmentBytes = 0;
        var completedCount = 0;
        var totalSegs = segments.Count;

        // Represent each worker slot as a visual SegmentInfo row so the UI shows parallel connections working!
        var workerRows = Enumerable.Range(0, workerCount)
            .Select(i => new SegmentInfo { Index = i, Start = 0, End = 999, Downloaded = 0, ActualBytes = 0 })
            .ToArray();

        var reportLock = new object();

        void ReportProgress()
        {
            if (onProgress is null) return;
            lock (reportLock)
            {
                var doneSegs = Volatile.Read(ref completedCount);
                var doneSegBytes = Volatile.Read(ref completedSegmentBytes);
                var bytesSoFar = Volatile.Read(ref downloadedBytes);

                long estimatedTotal;
                if (doneSegs >= totalSegs)
                {
                    estimatedTotal = bytesSoFar;
                }
                else if (doneSegs > 0)
                {
                    var avgPerSeg = (double)doneSegBytes / doneSegs;
                    estimatedTotal = Math.Max(bytesSoFar, totalInitBytes + (long)(avgPerSeg * totalSegs));
                }
                else
                {
                    estimatedTotal = Math.Max(bytesSoFar, totalSegs * 512L * 1024L);
                }

                var speed = meter.CurrentBytesPerSecond;
                TimeSpan? eta = SpeedMeter.EstimateRemaining(estimatedTotal - bytesSoFar, speed);

                var snapshots = workerRows.Select(w => w.Clone()).ToList();
                onProgress(bytesSoFar, estimatedTotal, speed, eta, snapshots);
            }
        }

        var indexedSegments = segments.Select((s, pos) => (Pos: pos, Seg: s)).ToList();
        var queue = new System.Collections.Concurrent.ConcurrentQueue<(int Pos, HlsSegment Seg)>(indexedSegments);
        var expectedPerWorker = Math.Max(1, (totalSegs + workerCount - 1) / workerCount);
        for (var i = 0; i < workerCount; i++)
        {
            workerRows[i].Start = i * expectedPerWorker * 1000L;
            workerRows[i].End = workerRows[i].Start + expectedPerWorker * 1000L - 1;
            workerRows[i].ActualBytes = 0;
        }

        // Smooth 100ms live telemetry loop while workers stream segment chunks in parallel
        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var tickerCts = CancellationTokenSource.CreateLinkedTokenSource(workerCts.Token);
        var tickerTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            try
            {
                while (await timer.WaitForNextTickAsync(tickerCts.Token).ConfigureAwait(false))
                    ReportProgress();
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        Exception? firstWorkerError = null;
        var tasks = Enumerable.Range(0, workerCount).Select(async workerIdx =>
        {
            var row = workerRows[workerIdx];
            var assignedDone = 0;
            long workerBytes = 0;

            try
            {
                while (queue.TryDequeue(out var entry))
                {
                    workerCts.Token.ThrowIfCancellationRequested();
                    var seg = entry.Seg;
                    long inFlightForSeg = 0;
                    byte[] data = await FetchWithRetryAsync(
                        http, seg.Url, referer, origin, userAgent, workerCts.Token,
                        onChunkRead: chunk =>
                        {
                            inFlightForSeg += chunk;
                            Interlocked.Add(ref downloadedBytes, chunk);
                            if (chunk > 0) meter.Add(chunk);
                            workerBytes += chunk;
                            row.ActualBytes = Math.Max(0, workerBytes);
                            var avgSeg = Volatile.Read(ref completedCount) > 0
                                ? Math.Max(65536L, Volatile.Read(ref completedSegmentBytes) / Volatile.Read(ref completedCount))
                                : 512L * 1024L;
                            var partialSlot = Math.Min(950L, (long)(Math.Max(0, inFlightForSeg) * 950.0 / avgSeg));
                            row.Downloaded = Math.Min(row.Length, assignedDone * 1000L + partialSlot);
                        },
                        onAttemptRollback: rollbackBytes =>
                        {
                            inFlightForSeg = 0;
                            if (rollbackBytes > 0)
                            {
                                Interlocked.Add(ref downloadedBytes, -rollbackBytes);
                                workerBytes = Math.Max(0, workerBytes - rollbackBytes);
                                row.ActualBytes = workerBytes;
                            }
                            row.Downloaded = Math.Min(row.Length, assignedDone * 1000L);
                        },
                        extraHeaders: extraHeaders,
                        originUri: originUri,
                        throttle: throttle,
                        rangeStart: seg.ByteRangeStart,
                        rangeEnd: seg.ByteRangeEnd).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(seg.KeyUrl))
                    {
                        var key = await GetKeyAsync(seg.KeyUrl!, workerCts.Token).ConfigureAwait(false);
                        data = DecryptAes128(data, key, seg.ExplicitIv, seg.Index);
                    }

                    var partPath = Path.Combine(segDir, $"{entry.Pos:D6}.part");
                    await File.WriteAllBytesAsync(partPath, data, workerCts.Token).ConfigureAwait(false);

                    Interlocked.Add(ref completedSegmentBytes, data.Length);
                    Interlocked.Increment(ref completedCount);

                    assignedDone++;
                    row.Downloaded = Math.Min(row.Length, assignedDone * 1000L);
                }
                row.Downloaded = row.Length;
            }
            catch (OperationCanceledException) when (workerCts.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Fail-fast: cancel all sibling workers immediately so we don't download gigabytes after a fatal error.
                Interlocked.CompareExchange(ref firstWorkerError, ex, null);
                try { workerCts.Cancel(); } catch { }
                throw;
            }
        });

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch when (!ct.IsCancellationRequested && firstWorkerError is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstWorkerError);
        }
        finally
        {
            tickerCts.Cancel();
            await tickerTask.ConfigureAwait(false);
        }
        ReportProgress();

        // Concatenate all segments in order into outputStreamPath (emitting each init map before its first segment).
        await using (var outStream = new FileStream(outputStreamPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
        {
            HlsInitMap? lastWrittenMap = null;
            var buffer = new byte[131072];
            for (var i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                if (seg.InitMap is { } map && !Equals(map, lastWrittenMap) && initMapBytes.TryGetValue(map, out var mapBytes) && mapBytes.Length > 0)
                {
                    await outStream.WriteAsync(mapBytes, ct).ConfigureAwait(false);
                    lastWrittenMap = map;
                }

                var partPath = Path.Combine(segDir, $"{i:D6}.part");
                await using (var partStream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                {
                    int read;
                    while ((read = await partStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        await outStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                try { File.Delete(partPath); } catch { }
            }
        }

        try { Directory.Delete(segDir, recursive: true); } catch { }
    }

    internal static (long MediaSequence, List<HlsSegment> Segments) ParseMediaSegments(string text, Uri baseUri)
    {
        text = text.TrimStart('\uFEFF');
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var segments = new List<HlsSegment>();
        string? currentKeyUrl = null;
        byte[]? currentIv = null;
        HlsInitMap? currentInitMap = null;
        long mediaSequence = 0;
        var nextDuration = 0.0;
        long? nextByteRangeLength = null;
        long? nextByteRangeOffset = null;
        long runningByteRangeOffset = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart('\uFEFF');
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaSequence);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributes(line["#EXT-X-KEY:".Length..]);
                var method = attrs.GetValueOrDefault("METHOD") ?? "NONE";
                if (string.Equals(method, "NONE", StringComparison.OrdinalIgnoreCase))
                {
                    currentKeyUrl = null;
                    currentIv = null;
                }
                else if (string.Equals(method, "AES-128", StringComparison.OrdinalIgnoreCase))
                {
                    if (attrs.TryGetValue("KEYFORMAT", out var kf) && !string.IsNullOrWhiteSpace(kf) &&
                        !string.Equals(kf, "identity", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new NotSupportedException($"Unsupported HLS key format '{kf}'.");
                    }
                    if (!attrs.TryGetValue("URI", out var kuri) || !TryResolveHttpUri(baseUri, kuri, out var resolvedKey))
                        throw new NotSupportedException("HLS AES-128 key URI is missing or uses an unsupported scheme.");
                    currentKeyUrl = resolvedKey!.AbsoluteUri;
                    currentIv = attrs.TryGetValue("IV", out var ivHex) ? ParseHexIv(ivHex) : null;
                }
                else
                {
                    throw new NotSupportedException($"HLS stream uses unsupported encryption method '{method}' (DRM-protected streams cannot be decrypted).");
                }
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributes(line["#EXT-X-MAP:".Length..]);
                if (attrs.TryGetValue("URI", out var muri) && TryResolveHttpUri(baseUri, muri, out var resolvedMap))
                {
                    long? mapStart = null, mapEnd = null;
                    if (attrs.TryGetValue("BYTERANGE", out var brSpec) && TryParseByteRange(brSpec, 0, out var ms, out var me))
                    {
                        mapStart = ms;
                        mapEnd = me;
                    }
                    currentInitMap = new HlsInitMap(resolvedMap!.AbsoluteUri, currentKeyUrl, currentIv, mapStart, mapEnd);
                }
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
            {
                var spec = line["#EXT-X-BYTERANGE:".Length..].Trim();
                var parts = spec.Split('@');
                if (long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var len) && len > 0)
                {
                    nextByteRangeLength = len;
                    nextByteRangeOffset = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var off) && off >= 0
                        ? off
                        : runningByteRangeOffset;
                }
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var durPart = line["#EXTINF:".Length..].Split(',')[0].Trim();
                double.TryParse(durPart, NumberStyles.Float, CultureInfo.InvariantCulture, out nextDuration);
            }
            else if (!line.StartsWith('#'))
            {
                if (!TryResolveHttpUri(baseUri, line, out var segUri)) continue;
                var seqIndex = mediaSequence + segments.Count;
                long? brStart = null, brEnd = null;
                if (nextByteRangeLength is > 0 && nextByteRangeOffset is >= 0)
                {
                    brStart = nextByteRangeOffset.Value;
                    brEnd = brStart.Value + nextByteRangeLength.Value - 1;
                    runningByteRangeOffset = brEnd.Value + 1;
                }
                else
                {
                    runningByteRangeOffset = 0;
                }

                segments.Add(new HlsSegment(seqIndex, segUri!.AbsoluteUri, nextDuration, currentKeyUrl, currentIv, brStart, brEnd, currentInitMap));
                nextDuration = 0;
                nextByteRangeLength = null;
                nextByteRangeOffset = null;
            }
        }

        return (mediaSequence, segments);
    }

    private static bool TryParseByteRange(string spec, long defaultOffset, out long start, out long end)
    {
        start = end = 0;
        var parts = spec.Trim().Split('@');
        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var len) || len <= 0)
            return false;
        start = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var off) && off >= 0
            ? off
            : defaultOffset;
        end = start + len - 1;
        return true;
    }

    internal static byte[] DecryptAes128(byte[] cipherText, byte[] key, byte[]? explicitIv, long mediaSequence)
    {
        if (key.Length != 16)
            throw new InvalidDataException($"HLS AES-128 key must be 16 bytes (got {key.Length}).");
        var iv = explicitIv;
        if (iv is null || iv.Length != 16)
        {
            iv = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(8, 8), unchecked((ulong)mediaSequence));
        }

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(cipherText, 0, cipherText.Length);
    }

    internal static byte[] ParseHexIv(string hex)
    {
        var trimmed = hex.Trim();
        var clean = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (clean.Length == 0 || clean.Length > 32)
            throw new FormatException($"Invalid HLS AES-128 IV '{hex}'.");
        if (clean.Length < 32)
            clean = clean.PadLeft(32, '0');
        return Convert.FromHexString(clean);
    }

    private static string BuildVariantLabel(int? height, long? bandwidth, string? name)
    {
        string head;
        if (height is > 0)
        {
            var badge = height.Value switch
            {
                >= 2160 => " 4K",
                >= 1440 => " 2K",
                1080 => " Full HD",
                720 => " HD",
                _ => "",
            };
            head = $"{height.Value}p{badge}";
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            head = name!;
        }
        else
        {
            head = "Stream";
        }

        if (bandwidth is > 0)
        {
            var mbps = bandwidth.Value / 1_000_000.0;
            return $"{head} (MP4 · {mbps:F1} Mbps)";
        }
        return $"{head} (MP4)";
    }

    private static double EstimateTotalDuration(string text)
    {
        var sum = 0.0;
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase)) continue;
            var durPart = line["#EXTINF:".Length..].Split(',')[0].Trim();
            if (double.TryParse(durPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                sum += d;
        }
        return sum;
    }

    private static Dictionary<string, string> ParseAttributes(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttrRegex.Matches(raw))
        {
            var key = m.Groups[1].Value;
            var val = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            dict[key] = val;
        }
        return dict;
    }

    private static HttpRequestMessage BuildRequest(
        string url, string? referer, string? origin, string? userAgent,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        Uri? originUri = null,
        long? rangeStart = null,
        long? rangeEnd = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            req.Headers.UserAgent.Clear();
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }
        if (!string.IsNullOrWhiteSpace(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var refUri))
        {
            req.Headers.Referrer = refUri;
        }
        if (!string.IsNullOrWhiteSpace(origin))
        {
            req.Headers.TryAddWithoutValidation("Origin", origin);
        }
        if (extraHeaders is { Count: > 0 })
        {
            var targetUri = req.RequestUri;
            var sameOrigin = originUri is null || targetUri is null || EngineHttp.SameOrigin(originUri, targetUri);
            foreach (var kvp in extraHeaders)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) ||
                    string.Equals(kvp.Value, DownloadManager.Core.Security.HeaderSanitiser.Redacted, StringComparison.Ordinal))
                    continue;
                if (!sameOrigin && EngineHttp.IsSensitiveHeader(kvp.Key))
                    continue;
                if (req.Headers.Contains(kvp.Key)) req.Headers.Remove(kvp.Key);
                req.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
            }
        }
        if (rangeStart is >= 0 && rangeEnd is >= 0 && rangeEnd >= rangeStart)
        {
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(rangeStart.Value, rangeEnd.Value);
        }
        return req;
    }

    private static async Task<HttpResponseMessage> SendWithTimeoutAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HeadersTimeout);
        try
        {
            return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for HLS server response headers.");
        }
    }

    private static async Task<byte[]> ReadStreamWithTimeoutAsync(
        HttpResponseMessage resp, CancellationToken ct,
        int? maxBytes = null,
        Action<int>? onChunkRead = null,
        Action<long>? onAttemptRollback = null,
        BandwidthThrottle? throttle = null)
    {
        var capacity = resp.Content.Headers.ContentLength is > 0 and < 64 * 1024 * 1024
            ? (int)resp.Content.Headers.ContentLength.Value
            : 65536;
        using var ms = new MemoryStream(capacity);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(32768);
        long attemptBytes = 0;
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            while (true)
            {
                using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeoutCts.CancelAfter(ReadTimeout);
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readTimeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("Timed out waiting for HLS stream data.");
                }
                if (read == 0) break;

                attemptBytes += read;
                if (maxBytes is > 0 && attemptBytes > maxBytes.Value)
                    throw new InvalidDataException($"HLS playlist exceeded maximum allowed size ({maxBytes.Value} bytes).");

                if (throttle is not null)
                    await throttle.WaitAsync(read, ct).ConfigureAwait(false);

                ms.Write(buffer, 0, read);
                onChunkRead?.Invoke(read);
            }
            return ms.ToArray();
        }
        catch
        {
            if (attemptBytes > 0) onAttemptRollback?.Invoke(attemptBytes);
            throw;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<(string Text, Uri FinalUri)> FetchTextAsync(
        HttpClient http, string url, string? referer, string? origin, string? userAgent, CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null, Uri? originUri = null)
    {
        using var req = BuildRequest(url, referer, origin, userAgent, extraHeaders, originUri);
        using var resp = await SendWithTimeoutAsync(http, req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(url);
        var bytes = await ReadStreamWithTimeoutAsync(resp, ct, maxBytes: MaxPlaylistBytes).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        return (text, finalUri);
    }

    private static async Task<byte[]> FetchBytesAsync(
        HttpClient http, string url, string? referer, string? origin, string? userAgent, CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null, Uri? originUri = null,
        long? rangeStart = null, long? rangeEnd = null)
    {
        using var req = BuildRequest(url, referer, origin, userAgent, extraHeaders, originUri, rangeStart, rangeEnd);
        using var resp = await SendWithTimeoutAsync(http, req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var data = await ReadStreamWithTimeoutAsync(resp, ct).ConfigureAwait(false);
        return SliceIfServerIgnoredRange(data, resp, rangeStart, rangeEnd);
    }

    private static async Task<byte[]> FetchBytesStreamingAsync(
        HttpClient http, string url, string? referer, string? origin, string? userAgent, CancellationToken ct,
        Action<int>? onChunkRead, Action<long>? onAttemptRollback,
        IReadOnlyDictionary<string, string>? extraHeaders = null, Uri? originUri = null,
        BandwidthThrottle? throttle = null, long? rangeStart = null, long? rangeEnd = null)
    {
        using var req = BuildRequest(url, referer, origin, userAgent, extraHeaders, originUri, rangeStart, rangeEnd);
        using var resp = await SendWithTimeoutAsync(http, req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var data = await ReadStreamWithTimeoutAsync(resp, ct, maxBytes: null, onChunkRead, onAttemptRollback, throttle).ConfigureAwait(false);
        return SliceIfServerIgnoredRange(data, resp, rangeStart, rangeEnd);
    }

    private static byte[] SliceIfServerIgnoredRange(byte[] data, HttpResponseMessage resp, long? rangeStart, long? rangeEnd)
    {
        if (rangeStart is not >= 0 || rangeEnd is not >= 0 || rangeEnd < rangeStart)
            return data;
        if (resp.StatusCode == System.Net.HttpStatusCode.PartialContent)
            return data;
        // Server ignored Range and returned 200 with full body: slice out the requested byte range.
        var start = rangeStart.Value;
        var length = rangeEnd.Value - start + 1;
        if (start >= 0 && start + length <= data.Length && length <= int.MaxValue)
        {
            var sliced = new byte[length];
            Buffer.BlockCopy(data, (int)start, sliced, 0, (int)length);
            return sliced;
        }
        return data;
    }

    private static bool IsPermanentHttpError(Exception ex) =>
        ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest
            or System.Net.HttpStatusCode.Unauthorized
            or System.Net.HttpStatusCode.Forbidden
            or System.Net.HttpStatusCode.NotFound
            or System.Net.HttpStatusCode.Gone };

    private static async Task<byte[]> FetchWithRetryAsync(
        HttpClient http, string url, string? referer, string? origin, string? userAgent, CancellationToken ct,
        Action<int>? onChunkRead = null, Action<long>? onAttemptRollback = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null, Uri? originUri = null,
        BandwidthThrottle? throttle = null, long? rangeStart = null, long? rangeEnd = null)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await FetchBytesStreamingAsync(http, url, referer, origin, userAgent, ct, onChunkRead, onAttemptRollback,
                    extraHeaders, originUri, throttle, rangeStart, rangeEnd).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsPermanentHttpError(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt < 3)
                    await Task.Delay(350 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
        throw last!;
    }

    private static async Task<bool> TryRunFfmpegAsync(string ffmpegPath, IReadOnlyList<string> args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc is null) return false;

        using var killReg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        // Drain stdout & stderr concurrently so ffmpeg never deadlocks on a full 4 KB Windows pipe buffer.
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(1500); } catch { }
            throw;
        }
    }
}
