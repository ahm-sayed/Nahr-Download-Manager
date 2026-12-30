using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using DownloadManager.Core.Abstractions;
using DownloadManager.Core.Models;
using DownloadManager.Core.Security;
using DownloadManager.Data;
using DownloadManager.Engine;
using DownloadManager.Engine.Hls;
using DownloadManager.Engine.YouTube;
using DownloadManager.Presentation.Localization;
using DownloadManager.Presentation.Services;
using DownloadManager.Presentation.Settings;
using DownloadManager.Presentation.ViewModels;

namespace DownloadManager.Verification;

/// <summary>Regression tests covering end-to-end audit fixes across Core, Data, Engine, HLS, YouTube, ExtensionServer, and Presentation.</summary>
public static class AuditRegressionTests
{
    public static IEnumerable<TestCase> All() =>
    [
        new("audit/http-probe: RFC 9110 HEAD 200 OK with Accept-Ranges falls through to GET Range: 0-0 for multi-segment", async env =>
        {
            var payload = new byte[256 * 1024];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);

            var port = 40000 + Random.Shared.Next(10000);
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            var sawHead = 0;
            var sawGetRange = 0;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(env.Ct);
            var loop = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync().WaitAsync(cts.Token); }
                    catch { break; }

                    ctx.Response.Headers["Accept-Ranges"] = "bytes";
                    ctx.Response.ContentType = "application/octet-stream";

                    if (ctx.Request.HttpMethod == "HEAD")
                    {
                        Interlocked.Increment(ref sawHead);
                        // Standard RFC 9110 server ignores Range on HEAD and answers 200 OK + Accept-Ranges: bytes
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = payload.Length;
                    }
                    else
                    {
                        var range = ctx.Request.Headers["Range"];
                        if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes="))
                        {
                            Interlocked.Increment(ref sawGetRange);
                            var parts = range[6..].Split('-');
                            var from = int.Parse(parts[0]);
                            var to = int.Parse(parts[1]);
                            var count = to - from + 1;
                            ctx.Response.StatusCode = 206;
                            ctx.Response.Headers["Content-Range"] = $"bytes {from}-{to}/{payload.Length}";
                            ctx.Response.ContentLength64 = count;
                            await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(from, count));
                        }
                        else
                        {
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentLength64 = payload.Length;
                            await ctx.Response.OutputStream.WriteAsync(payload);
                        }
                    }
                    try { ctx.Response.Close(); } catch { }
                }
            });

            try
            {
                var engine = env.NewEngine();
                var item = await engine.AddAsync(new AddDownloadRequest($"http://127.0.0.1:{port}/rfc9110.bin", env.Dir) { Connections = 4 }, env.Ct);
                await engine.StartAsync(item.Id, env.Ct);
                await engine.WaitAsync(item.Id, env.Ct);

                var done = engine.Get(item.Id)!;
                Assert.Equal(DownloadStatus.Completed, done.Status, "download completed");
                Assert.True(done.SupportsRanges, "RFC 9110 HEAD 200 server must be detected as supporting ranges");
                Assert.True(done.Segments.Count > 1 || sawGetRange >= 2, $"expected segmented download (segs={done.Segments.Count}, rangedGets={sawGetRange})");
                Assert.True(sawHead >= 1, "initial HEAD was sent");
                var actual = await File.ReadAllBytesAsync(done.FilePath, env.Ct);
                Assert.Equal(payload.Length, actual.Length, "downloaded byte count matches");
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
                await loop;
            }
        }),

        new("audit/redirect: cross-origin redirect strips Cookie, Authorization, and X-Api-Key headers", async env =>
        {
            var portA = 40000 + Random.Shared.Next(5000);
            var portB = portA + 1;
            using var listenerA = new HttpListener();
            using var listenerB = new HttpListener();
            listenerA.Prefixes.Add($"http://127.0.0.1:{portA}/");
            listenerB.Prefixes.Add($"http://127.0.0.1:{portB}/");
            listenerA.Start();
            listenerB.Start();

            string? leakedCookie = null;
            string? leakedAuth = null;
            string? leakedApiKey = null;
            var payload = Encoding.UTF8.GetBytes("hello-safe-redirect");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(env.Ct);
            var loopA = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listenerA.GetContextAsync().WaitAsync(cts.Token); }
                    catch { break; }
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = $"http://127.0.0.1:{portB}/cdn.bin";
                    try { ctx.Response.Close(); } catch { }
                }
            });
            var loopB = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listenerB.GetContextAsync().WaitAsync(cts.Token); }
                    catch { break; }
                    leakedCookie ??= ctx.Request.Headers["Cookie"];
                    leakedAuth ??= ctx.Request.Headers["Authorization"];
                    leakedApiKey ??= ctx.Request.Headers["X-Api-Key"];
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = payload.Length;
                    if (ctx.Request.HttpMethod != "HEAD")
                        await ctx.Response.OutputStream.WriteAsync(payload);
                    try { ctx.Response.Close(); } catch { }
                }
            });

            try
            {
                var engine = env.NewEngine();
                var added = await engine.AddAsync(new AddDownloadRequest($"http://127.0.0.1:{portA}/start.bin", env.Dir)
                {
                    ExtraHeaders = new Dictionary<string, string>
                    {
                        ["Cookie"] = "session=TOPSECRET",
                        ["Authorization"] = "Bearer SECRET_TOKEN",
                        ["X-Api-Key"] = "API_SECRET",
                    }
                }, env.Ct);

                // Also verify AddAsync/Get/GetAll never leak raw secrets externally
                Assert.Equal(HeaderSanitiser.Redacted, added.ExtraHeaders!["Cookie"], "AddAsync return sanitised");
                Assert.Equal(HeaderSanitiser.Redacted, engine.Get(added.Id)!.ExtraHeaders!["Authorization"], "Get() sanitised");

                await engine.StartAsync(added.Id, env.Ct);
                await engine.WaitAsync(added.Id, env.Ct);

                Assert.Equal(DownloadStatus.Completed, engine.Get(added.Id)!.Status, "redirected download completed");
                Assert.True(leakedCookie is null, $"Cookie leaked to cross-origin CDN: {leakedCookie}");
                Assert.True(leakedAuth is null, $"Authorization leaked to cross-origin CDN: {leakedAuth}");
                Assert.True(leakedApiKey is null, $"X-Api-Key leaked to cross-origin CDN: {leakedApiKey}");
            }
            finally
            {
                cts.Cancel();
                listenerA.Stop();
                listenerB.Stop();
                await Task.WhenAll(loopA, loopB);
            }
        }),

        new("audit/engine: CancelAsync(deletePartialFile:false) keeps .part and TokenBucket wakes on unlimited", async env =>
        {
            env.Server.State.SlowChunkDelayMs = 20;
            const long size = 4 * 1024 * 1024;
            var engine = env.NewEngine();
            var item = await engine.AddAsync(new AddDownloadRequest(env.Server.Url("range+slow", size).AbsoluteUri, env.Dir) { Connections = 2 }, env.Ct);
            await engine.StartAsync(item.Id, env.Ct);
            await env.WaitForFractionAsync(engine, item.Id, 0.15, size);

            await engine.CancelAsync(item.Id, deletePartialFile: false);
            var afterCancel = engine.Get(item.Id)!;
            Assert.Equal(DownloadStatus.Cancelled, afterCancel.Status, "cancelled");
            Assert.True(File.Exists(afterCancel.TempFilePath), "CancelAsync(deletePartialFile: false) must preserve .part file");

            // TokenBucketSpeedLimiter wakes sleeping caller immediately when set to unlimited (0)
            var limiter = new TokenBucketSpeedLimiter(1024); // 1 KB/s
            var throttle = new BandwidthThrottle(limiter, null);
            var sw = Stopwatch.StartNew();
            var waitTask = throttle.WaitAsync(20 * 1024, env.Ct).AsTask(); // would otherwise sleep ~20s
            await Task.Delay(80, env.Ct);
            limiter.BytesPerSecond = 0; // unlimited -> wake immediately
            await waitTask.WaitAsync(TimeSpan.FromSeconds(2), env.Ct);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"sleeping worker should wake immediately (took {sw.Elapsed.TotalSeconds:0.00}s)");
        }),

        new("audit/math: SpeedMeter, SegmentPlanner, and RetryPolicy edge cases", _ =>
        {
            Assert.True(SpeedMeter.EstimateRemaining(long.MaxValue, 1.0) is null, "overflow ETA returns null");
            Assert.True(SpeedMeter.EstimateRemaining(1000, double.NaN) is null, "NaN speed returns null");
            Assert.True(SpeedMeter.EstimateRemaining(1000, double.PositiveInfinity) is null, "Infinity speed returns null");

            // 512 KiB + 1 with 512 KiB min segment size must not split into two 256 KiB segments
            var segs = SegmentPlanner.Plan(512 * 1024 + 1, connections: 8, minSegmentSize: 512 * 1024);
            Assert.Equal(1, segs.Count, "SegmentPlanner respects minSegmentSize");

            var zeroBase = new RetryPolicy(5, TimeSpan.Zero, TimeSpan.FromSeconds(5), jitter: 0.2);
            var d = zeroBase.GetDelay(2000); // previously 0 * Infinity -> NaN ArgumentException
            Assert.Equal(TimeSpan.Zero, d, "zero baseDelay with large failures never throws");

            var wrappedTls = new IOException("tls handshake failed", new AuthenticationException("cert invalid"));
            Assert.True(!RetryPolicy.IsTransient(wrappedTls), "IOException wrapping AuthenticationException is permanent");
            return Task.CompletedTask;
        }),

        new("audit/sqlite-v3: v2 DB migrates to v3 and persists Referer, UserAgent, Priority, and HLS metadata", async env =>
        {
            var dbPath = Path.Combine(env.Dir, "v2.db");
            Guid legacyId;
            using (var db = SqliteDatabase.Open(dbPath))
            {
                db.Execute("DROP TABLE segments");
                db.Execute("DROP TABLE downloads");
                db.Execute("""
                    CREATE TABLE downloads (
                        id TEXT PRIMARY KEY, url TEXT NOT NULL, final_url TEXT NOT NULL, file_name TEXT NOT NULL,
                        file_path TEXT NOT NULL, category TEXT NOT NULL, total_bytes INTEGER NULL,
                        supports_ranges INTEGER NOT NULL, etag TEXT NULL, last_modified TEXT NULL, content_type TEXT NULL,
                        status INTEGER NOT NULL, error TEXT NULL, connections INTEGER NOT NULL, speed_limit INTEGER NOT NULL,
                        single_stream_bytes INTEGER NOT NULL, created_at TEXT NOT NULL, completed_at TEXT NULL,
                        group_id TEXT NULL, group_title TEXT NULL)
                    """);
                db.Execute("""
                    CREATE TABLE segments (
                        download_id TEXT NOT NULL REFERENCES downloads(id) ON DELETE CASCADE,
                        idx INTEGER NOT NULL, start_byte INTEGER NOT NULL, end_byte INTEGER NOT NULL,
                        downloaded INTEGER NOT NULL, PRIMARY KEY (download_id, idx))
                    """);
                legacyId = Guid.NewGuid();
                db.Execute("INSERT INTO downloads VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    legacyId, "https://example.com/a.bin", "https://example.com/a.bin", "a.bin", "a.bin", "General", 10L, 1, null, null, null,
                    (int)DownloadStatus.Paused, null, 4, 0L, 0L, DateTimeOffset.UtcNow, null, "g1", "Group 1");
                db.Execute("PRAGMA user_version = 2");
            }

            using var migrated = SqliteDatabase.Open(dbPath);
            Assert.Equal(3L, migrated.QueryScalar<long>("PRAGMA user_version"), "migrated to v3");
            var store = new SqliteDownloadStore(migrated);
            var oldRow = await store.GetAsync(legacyId);
            Assert.True(oldRow is not null && oldRow.GroupId == "g1" && oldRow.Priority == 50, "v2 row preserved");

            var hlsItem = new DownloadItem
            {
                Url = "https://cdn.example.com/live/master.m3u8",
                FinalUrl = "https://cdn.example.com/live/master.m3u8",
                FileName = "movie.mp4",
                FilePath = Path.Combine(env.Dir, "movie.mp4"),
                Referer = "https://site.example.com/watch",
                UserAgent = "CustomAgent/1.0",
                Priority = 120,
                IsHlsStream = true,
                HlsOrigin = "https://site.example.com",
                HlsCompanionAudioUrl = "https://cdn.example.com/live/audio.m3u8",
                HlsAudioOnly = true,
                HlsAudioExt = "mp3",
                HlsAudioBitrateKbps = 320,
                ExtraHeaders = new Dictionary<string, string> { ["Cookie"] = "SECRET_NEVER_SAVED" }
            };
            await store.SaveAsync(hlsItem);
            var roundTrip = (await store.GetAsync(hlsItem.Id))!;
            Assert.Equal("https://site.example.com/watch", roundTrip.Referer, "Referer persisted");
            Assert.Equal("CustomAgent/1.0", roundTrip.UserAgent, "UserAgent persisted");
            Assert.Equal(120, roundTrip.Priority, "Priority persisted");
            Assert.True(roundTrip.IsHlsStream && roundTrip.HlsAudioOnly && roundTrip.HlsAudioBitrateKbps == 320, "HLS metadata persisted");
            Assert.True(roundTrip.ExtraHeaders is null, "sensitive Cookie still not persisted");
        }),

        new("audit/extension-server: blocks cross-site web origins, caps chunked body size, handles null qualities", async env =>
        {
            var port = 40000 + Random.Shared.Next(10000);
            await using var server = new ExtensionServer(port);
            ExtensionDownloadRequest? received = null;
            server.DownloadRequested += (_, r) => received = r;
            server.Start();

            using var http = new HttpClient();

            // 1. Web origin rejected with 403 and no CORS/PNA headers
            var evilReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/fallbacks");
            evilReq.Headers.Add("Origin", "https://evil.example");
            var evilResp = await http.SendAsync(evilReq, env.Ct);
            Assert.Equal(403, (int)evilResp.StatusCode, "web origin must be rejected with 403");
            Assert.True(!evilResp.Headers.Contains("Access-Control-Allow-Origin"), "no ACAO for web origin");
            Assert.True(!evilResp.Headers.Contains("Access-Control-Allow-Private-Network"), "no PNA header");

            // 2. Cross-site no-cors fetch (Sec-Fetch-Site: cross-site without Origin) rejected with 403
            var noCorsReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/show");
            noCorsReq.Headers.Add("Sec-Fetch-Site", "cross-site");
            var noCorsResp = await http.SendAsync(noCorsReq, env.Ct);
            Assert.Equal(403, (int)noCorsResp.StatusCode, "Sec-Fetch-Site: cross-site must be rejected with 403");

            // 3. Null quality entry & non-http auxiliary URLs sanitized safely without NRE
            var payload = """{"url":"https://example.com/v.mp4","masterUrl":"file:///etc/passwd","qualities":[null,{"label":"720p","url":"https://example.com/720.mp4","audioUrl":"javascript:alert(1)"}]}""";
            var okResp = await http.PostAsync($"http://127.0.0.1:{port}/prompt",
                new StringContent(payload, Encoding.UTF8, "application/json"), env.Ct);
            Assert.Equal(200, (int)okResp.StatusCode, "valid request accepted");
            Assert.NotNull(received, "request received");
            Assert.True(received!.MasterUrl is null, "non-http masterUrl stripped");
            Assert.Equal(1, received.Qualities!.Count, "null quality skipped");
            Assert.True(received.Qualities[0].AudioUrl is null, "non-http audioUrl stripped");

            // 4. Chunked request exceeding 1MB rejected with 413
            var bigBytes = new byte[1_100_000];
            Array.Fill(bigBytes, (byte)'a');
            var chunkedReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/add")
            {
                Content = new StreamContent(new MemoryStream(bigBytes))
            };
            chunkedReq.Headers.TransferEncodingChunked = true;
            var bigResp = await http.SendAsync(chunkedReq, env.Ct);
            Assert.Equal(413, (int)bigResp.StatusCode, "oversized chunked body must return 413");
        }),

        new("audit/hls: UTF-8 BOM, BYTERANGE, SAMPLE-AES rejection, key length validation, and /hls/ binary guard", _ =>
        {
            var baseUri = new Uri("https://cdn.example.com/stream/playlist.m3u8");

            // UTF-8 BOM must not turn #EXTM3U into segment 0
            var bomPlaylist = "\uFEFF#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5000000000\n#EXT-X-BYTERANGE:1000@200\n#EXTINF:6.0,\nvideo.mp4\n#EXT-X-BYTERANGE:500\n#EXTINF:6.0,\nvideo.mp4\n#EXT-X-ENDLIST\n";
            var (seq, segs) = HlsStreamService.ParseMediaSegments(bomPlaylist, baseUri);
            Assert.Equal(5_000_000_000L, seq, "64-bit MEDIA-SEQUENCE parsed without int overflow");
            Assert.Equal(2, segs.Count, "BOM line ignored; exactly 2 media segments");
            Assert.Equal(200L, segs[0].ByteRangeStart!.Value, "seg 0 byterange start");
            Assert.Equal(1199L, segs[0].ByteRangeEnd!.Value, "seg 0 byterange end");
            Assert.Equal(1200L, segs[1].ByteRangeStart!.Value, "seg 1 implicit contiguous byterange start");
            Assert.Equal(1699L, segs[1].ByteRangeEnd!.Value, "seg 1 implicit contiguous byterange end");

            // SAMPLE-AES DRM throws NotSupportedException instead of silent corruption
            var drmPlaylist = "#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"https://cdn.example.com/key\"\n#EXTINF:4.0,\nseg0.ts\n";
            var threwDrm = false;
            try { HlsStreamService.ParseMediaSegments(drmPlaylist, baseUri); }
            catch (NotSupportedException) { threwDrm = true; }
            Assert.True(threwDrm, "SAMPLE-AES must throw NotSupportedException");

            // Invalid AES-128 key length throws InvalidDataException
            var threwKey = false;
            try { HlsStreamService.DecryptAes128([1, 2, 3], [1, 2, 3], null, 0); }
            catch (InvalidDataException) { threwKey = true; }
            Assert.True(threwKey, "invalid AES-128 key length must throw");

            // Short valid hex IV is left-padded to 16 bytes
            var shortIv = HlsStreamService.ParseHexIv("0x1a");
            Assert.Equal(16, shortIv.Length, "short hex IV padded to 16 bytes");
            Assert.Equal((byte)0x1a, shortIv[15], "short hex IV LSB preserved");

            // /hls/video.mp4 is NOT misclassified as an HLS playlist
            Assert.True(!HlsStreamService.LooksLikeHlsUrl("https://cdn.example.com/hls/video.mp4"), "/hls/video.mp4 is not an HLS manifest");
            Assert.True(HlsStreamService.LooksLikeHlsUrl("https://cdn.example.com/hls/master.m3u8"), "/hls/master.m3u8 is HLS");
            return Task.CompletedTask;
        }),

        new("audit/youtube: URL validation, option-injection guard, float filesize_approx, default audio, and portrait Shorts", async _ =>
        {
            Assert.True(!YouTubeService.IsYouTubeUrl("https://notyoutube.com/watch?v=dQw4w9WgXcQ"), "spoofed domain rejected");
            Assert.True(!YouTubeService.IsYouTubeUrl("https://evil.com/x.zip?ref=youtu.be/dQw4w9WgXcQ"), "query spoof rejected");
            Assert.True(YouTubeService.IsYouTubeUrl("https://www.youtube.com/live/dQw4w9WgXcQ"), "/live/ supported");
            Assert.Equal("dQw4w9WgXcQ", YouTubeService.ExtractVideoId("https://www.youtube.com/live/dQw4w9WgXcQ"), "extract /live/ ID");
            Assert.Equal("dQw4w9WgXcQ", YouTubeService.ExtractVideoId("https://www.youtube.com/watch?prev=12345678901&v=dQw4w9WgXcQ"), "does not match v= inside prev=");
            Assert.True(YouTubeService.IsPlaylistUrl("https://music.youtube.com/playlist?list=PL12345"), "music.youtube.com playlist detected");
            Assert.True(YouTubeService.IsPlaylistUrl("https://www.youtube.com/watch?list=PL12345&v=dQw4w9WgXcQ"), "list= first param detected");

            // Option injection URL starting with '-' rejected immediately
            var yt = new YouTubeService();
            var threwOpt = false;
            try { await yt.GetVideoInfoAsync("--exec=calc.exe"); }
            catch (YouTubeException) { threwOpt = true; }
            Assert.True(threwOpt, "URL starting with '-' rejected before yt-dlp");

            // Float filesize_approx in yt-dlp JSON parses without FormatException
            var ytDlpJson = """
                {
                  "id": "abc12345678",
                  "title": "Portrait Short",
                  "duration": 30.5,
                  "formats": [
                    { "format_id": "137", "url": "https://cdn.example.com/v1080.mp4", "ext": "mp4", "width": 1080, "height": 1920, "vcodec": "avc1", "acodec": "none", "filesize_approx": 12345678.5 },
                    { "format_id": "18", "url": "https://cdn.example.com/v360.mp4", "ext": "mp4", "width": 360, "height": 640, "vcodec": "avc1", "acodec": "mp4a", "filesize_approx": 2345678.25 },
                    { "format_id": "140", "url": "https://cdn.example.com/a128.m4a", "ext": "m4a", "vcodec": "none", "acodec": "mp4a", "abr": 128.4, "filesize_approx": 500000.5 }
                  ]
                }
                """;
            using (var doc = JsonDocument.Parse(ytDlpJson))
            {
                var parsed = yt.ParseVideoInfo(doc.RootElement, "https://www.youtube.com/shorts/abc12345678");
                Assert.True(parsed.Formats.Count == 3, "float filesize_approx parsed cleanly");
                var short1080 = parsed.Formats.First(f => f.FormatId == "137");
                Assert.Equal(1080, short1080.ResolutionP!.Value, "portrait 1080x1920 normalized to 1080p");
                Assert.True(short1080.DisplayLabel.StartsWith("1080p Full HD"), $"portrait Short labeled 1080p Full HD: {short1080.DisplayLabel}");
            }

            // Multi-audio InnerTube JSON picks original default track instead of larger foreign dub
            var nativeJson = """
                {
                  "playabilityStatus": { "status": "OK" },
                  "videoDetails": { "videoId": "abc12345678", "title": "Multi Audio", "lengthSeconds": "60" },
                  "streamingData": {
                    "adaptiveFormats": [
                      { "itag": 137, "url": "https://cdn.example.com/v.mp4", "mimeType": "video/mp4; codecs=\"avc1.640028\"", "width": 1920, "height": 1080, "contentLength": "20000000" },
                      { "itag": 140, "url": "https://cdn.example.com/dub-es.m4a", "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"", "contentLength": "9000000", "audioTrack": { "id": "es.4", "audioIsDefault": false } },
                      { "itag": 140, "url": "https://cdn.example.com/orig-en.m4a", "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"", "contentLength": "5000000", "audioTrack": { "id": "en.4", "audioIsDefault": true } }
                    ]
                  }
                }
                """;
            var nativeInfo = YouTubeService.ParseNativePlayerJson(nativeJson, "https://www.youtube.com/watch?v=abc12345678", "UA", hasFfmpeg: true, out string? _)!;
            var pickedVideo = nativeInfo.QualityOptions.First(f => f.HasVideo);
            Assert.Equal("https://cdn.example.com/orig-en.m4a", pickedVideo.AudioDirectUrl, "default original audio selected over larger foreign dub");
        }),

        new("audit/presentation: ApplyHttpProbe unknown size, ProbeStatus visibility, Dispose leak fix, SpeedLimitKBpsText, and NotifyFinished", async env =>
        {
            var loc = new Localizer { Language = Localizer.English };
            var session = new DownloadSessionViewModel(
                new ExtensionDownloadRequest { Url = "https://example.com/archive.bin", MediaType = "file" },
                env.Dir, loc, _ => null, (_, _) => Task.FromResult<DownloadItemViewModel?>(null));

            // 1. Unknown ContentLength must flip SizeText from "Checking file info…" to "Unknown size"
            session.ApplyHttpProbe("archive.bin", contentLength: null, contentType: "application/octet-stream");
            Assert.Equal(loc["unknown_size"], session.SizeText, "unknown size updated cleanly");

            // 2. ProbeStatus setter must raise PropertyChanged(HasActionStatus)
            var sawHasAction = false;
            session.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DownloadSessionViewModel.HasActionStatus)) sawHasAction = true; };
            session.ProbeStatus = "Probing…";
            Assert.True(sawHasAction && session.HasActionStatus, "ProbeStatus raises HasActionStatus");

            // 3. User-edited FileName must not be overwritten by late ApplyHttpProbe
            session.FileName = "my-custom-name.bin";
            session.ApplyHttpProbe("server-name.bin", 1024, "application/octet-stream");
            Assert.Equal("my-custom-name.bin", session.FileName, "user custom filename preserved");

            // 4. Dispose detaches from Localizer.PropertyChanged
            var notifiedAfterDispose = false;
            session.PropertyChanged += (_, _) => notifiedAfterDispose = true;
            session.Dispose();
            loc.Language = Localizer.Arabic;
            Assert.True(!notifiedAfterDispose, "disposed DownloadSessionViewModel does not leak Localizer subscription");

            // 5. SettingsViewModel clearing SpeedLimitKBpsText resets SpeedLimitKBps to 0
            var settingsVm = new SettingsViewModel(_ => { }, () => null);
            settingsVm.SpeedLimitKBps = 500;
            Assert.Equal("500", settingsVm.SpeedLimitKBpsText, "text synced from long");
            settingsVm.SpeedLimitKBpsText = "";
            Assert.Equal(0L, settingsVm.SpeedLimitKBps, "clearing box sets speed limit to 0 (unlimited)");

            // 6. NotifyFinished uses localized format string cleanly (no literal "{0}")
            await using var rig = await VmRig.CreateAsync(env);
            string? notifBody = null;
            await rig.Ui.Run(() =>
            {
                rig.Vm.NotificationsEnabled = true;
                rig.Vm.Notifications = new CapturingNotification((_, body, _) => notifBody = body);
            });
            var item = await rig.Engine.AddAsync(new AddDownloadRequest(env.Server.Url("range", 16 * 1024, "ok.bin").AbsoluteUri, env.Dir), env.Ct);
            await rig.Engine.StartAsync(item.Id, env.Ct);
            await rig.WaitUntilAsync(vm => vm.Downloads.Count == 1 && vm.Downloads[0].Status == DownloadStatus.Completed, "completed");
            Assert.True(notifBody is not null && !notifBody.Contains("{0}") && notifBody.Contains("ok.bin"), $"notification body formatted properly: {notifBody}");
        }),
    ];

    private sealed class CapturingNotification(Action<string, string, bool> onShow) : INotificationService
    {
        public void Show(string title, string message, bool isError = false) => onShow(title, message, isError);
    }
}
