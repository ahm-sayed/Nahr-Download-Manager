// Nahr Download Manager — MAIN-World HLS (#EXTM3U) Master/Variant Parser & Multi-Quality Detector
// Runs at document_start inside pages & embedded player iframes (e.g. cinejoy.pk / lightspeed.st / vidsrc / hls.js / jwplayer).
// - Parses #EXT-X-STREAM-INF master playlists into individual resolution choices (4K, 1080p, 720p, 480p, 360p).
// - Extracts resolution from URL paths (e.g. ".../2/1080p/playlist.m3u8" -> 1080p Full HD) and probes sibling resolutions.
// - Buffers all detected streams from document_start and replays them when content.js initializes.

(() => {
  if (window.__nahrMainWorldHooked) return;
  if (location.protocol !== "http:" && location.protocol !== "https:") return;
  if (/(^|\.)(challenges\.cloudflare\.com|cloudflarecaptcha\.com|hcaptcha\.com|recaptcha\.net)$/i.test(location.hostname)) {
    return;
  }
  window.__nahrMainWorldHooked = true;

  const origFetch = typeof window.fetch === "function" ? window.fetch.bind(window) : null;
  const reportedUrls = new Set();
  const probedSiblingBases = new Set();
  const probingUrls = new Set();
  const history = [];
  let lastPageKey = location.origin + location.pathname + location.search;

  const POST_ORIGIN = location.origin && location.origin !== "null" ? location.origin : "*";
  const SIGNED_QUERY_RX = /[?&](token|sig|signature|expires|hdnts|policy|auth|x-amz-signature)=/i;

  function resetIfPageChanged() {
    const key = location.origin + location.pathname + location.search;
    if (key !== lastPageKey) {
      lastPageKey = key;
      reportedUrls.clear();
      probedSiblingBases.clear();
      history.length = 0;
    }
    if (reportedUrls.size > 300) reportedUrls.clear();
    if (probedSiblingBases.size > 150) probedSiblingBases.clear();
  }

  window.addEventListener("popstate", resetIfPageChanged);

  const RES_TOKEN_RX = /(?<=[\/_\-\.\?=])(2160|1440|1080|720|576|540|480|360|240)(p)?(?=[\/_\-\.\?&]|$)/gi;
  const ATTR_RX = /([A-Z0-9\-]+)=(?:"([^"]*)"|([^,\s]*))/gi;
  const STANDARD_HEIGHTS = [2160, 1440, 1080, 720, 480, 360];

  function extractHeightFromText(str) {
    if (!str || typeof str !== "string") return null;
    const matches = [...str.matchAll(RES_TOKEN_RX)];
    if (matches.length === 0) return null;
    for (const m of matches) {
      if (m[2]) return parseInt(m[1], 10);
    }
    return parseInt(matches[matches.length - 1][1], 10);
  }

  function formatResHead(height) {
    if (!height || height <= 0) return "Stream";
    const badge =
      height >= 2160 ? " 4K" : height >= 1440 ? " 2K" : height === 1080 ? " Full HD" : height === 720 ? " HD" : "";
    return `${height}p${badge}`;
  }

  function buildVariantLabel(height, bandwidth, name, durSec) {
    const head = height > 0 ? formatResHead(height) : name || "Video Stream";
    const parts = ["MP4"];
    if (bandwidth && bandwidth > 0) {
      parts.push(`${(bandwidth / 1000000).toFixed(1)} Mbps`);
    }
    if (durSec && durSec > 60) {
      parts.push(`${Math.round(durSec / 60)} min`);
    }
    return `${head} (${parts.join(" · ")})`;
  }

  function parseAttrs(raw) {
    const map = {};
    if (!raw) return map;
    for (const m of raw.matchAll(ATTR_RX)) {
      map[m[1].toUpperCase()] = m[2] !== undefined ? m[2] : m[3] || "";
    }
    return map;
  }

  function estimateDurationSec(text) {
    let sum = 0;
    for (const line of text.split(/\r?\n/)) {
      if (line.startsWith("#EXTINF:")) {
        const d = parseFloat(line.slice(8).split(",")[0]);
        if (!isNaN(d) && d > 0) sum += d;
      }
    }
    return sum;
  }

  function parseMasterPlaylist(text, masterAbsUrl) {
    const lines = text
      .split(/\r?\n/)
      .map((l) => l.trim())
      .filter(Boolean);

    const audioGroups = {};
    for (const line of lines) {
      if (!line.toUpperCase().startsWith("#EXT-X-MEDIA:")) continue;
      const attrs = parseAttrs(line.slice(13));
      if ((attrs["TYPE"] || "").toUpperCase() === "AUDIO" && attrs["GROUP-ID"] && attrs["URI"]) {
        try {
          const resolvedAudio = new URL(attrs["URI"], masterAbsUrl).href;
          if (!audioGroups[attrs["GROUP-ID"]] || (attrs["DEFAULT"] || "").toUpperCase() === "YES") {
            audioGroups[attrs["GROUP-ID"]] = resolvedAudio;
          }
        } catch {}
      }
    }

    const rawVariants = [];
    for (let i = 0; i < lines.length - 1; i++) {
      const line = lines[i];
      if (!line.toUpperCase().startsWith("#EXT-X-STREAM-INF:")) continue;
      const attrs = parseAttrs(line.slice(18));

      let width = null;
      let height = null;
      if (attrs["RESOLUTION"]) {
        const parts = attrs["RESOLUTION"].split(/[xX]/);
        if (parts.length === 2) {
          width = parseInt(parts[0], 10) || null;
          height = parseInt(parts[1], 10) || null;
        }
      }
      const bandwidth = parseInt(attrs["BANDWIDTH"] || "0", 10) || null;
      const audioUrl = attrs["AUDIO"] && audioGroups[attrs["AUDIO"]] ? audioGroups[attrs["AUDIO"]] : null;

      let nextUri = null;
      for (let j = i + 1; j < lines.length; j++) {
        if (!lines[j].startsWith("#")) {
          nextUri = lines[j];
          i = j;
          break;
        }
      }
      if (!nextUri) continue;

      try {
        const resolvedUrl = new URL(nextUri, masterAbsUrl).href;
        if (!height) {
          height = extractHeightFromText(attrs["NAME"]) || extractHeightFromText(resolvedUrl);
        }
        const label = buildVariantLabel(height, bandwidth, attrs["NAME"], 0);
        rawVariants.push({
          label,
          url: resolvedUrl,
          audioUrl,
          extension: "mp4",
          height: height || null,
          width: width || null,
          bandwidth: bandwidth || null,
          mediaType: "hls",
          isMaster: false
        });
      } catch {}
    }

    // Deduplicate by height (keep highest bandwidth per height) and sort highest resolution first
    const byKey = new Map();
    for (const v of rawVariants) {
      const key = v.height ? `h:${v.height}` : `u:${v.url}`;
      const existing = byKey.get(key);
      if (!existing || (v.bandwidth || 0) > (existing.bandwidth || 0)) {
        byKey.set(key, v);
      }
    }

    return [...byKey.values()].sort((a, b) => (b.height || 0) - (a.height || 0) || (b.bandwidth || 0) - (a.bandwidth || 0));
  }

  function broadcastPayload(payload) {
    resetIfPageChanged();
    history.push(payload);
    if (history.length > 40) history.shift();
    try {
      window.postMessage(payload, POST_ORIGIN);
    } catch {}
  }

  // Replay buffered streams whenever content.js asks for them (strictly same-window origin check)
  window.addEventListener("message", (e) => {
    if (e.source !== window) return;
    if (e.data && e.data.__nahrRequestStreams) {
      resetIfPageChanged();
      for (const item of history) {
        try {
          window.postMessage(item, POST_ORIGIN);
        } catch {}
      }
    }
  });

  async function tryProbeSiblingsFromMainWorld(singleAbsUrl, selfHeight, durSec) {
    if (!origFetch || !selfHeight) return;
    // Never send speculative sibling probes against signed/tokenized URLs (would 403/404 and risk WAF bans).
    if (SIGNED_QUERY_RX.test(singleAbsUrl)) return;

    let parsed;
    try {
      parsed = new URL(singleAbsUrl);
    } catch {
      return;
    }

    // Restrict resolution token replacement strictly to pathname (never query strings like ?id=720).
    const path = parsed.pathname;
    const matches = [...path.matchAll(RES_TOKEN_RX)];
    if (matches.length === 0) return;

    let tokenMatch = null;
    for (const m of matches) {
      if (m[2]) tokenMatch = m;
    }
    if (!tokenMatch) return; // Require explicit 'p' suffix (e.g. 720p/1080p) for safe sibling probing

    const tokenIdx = tokenMatch.index;
    const tokenStr = tokenMatch[0];
    const basePath = path.slice(0, tokenIdx);
    const baseKey = parsed.origin + basePath;
    if (probedSiblingBases.has(baseKey)) return;
    probedSiblingBases.add(baseKey);

    const markProbing = (u) => {
      probingUrls.add(u);
      setTimeout(() => probingUrls.delete(u), 8000);
    };

    // 1. Check parent master.m3u8 / playlist.m3u8
    const lastSlash = basePath.lastIndexOf("/");
    if (lastSlash >= 0) {
      const parentDir = parsed.origin + basePath.slice(0, lastSlash + 1);
      for (const masterName of ["master.m3u8", "playlist.m3u8", "index.m3u8"]) {
        const candidateMaster = parentDir + masterName + parsed.search;
        if (candidateMaster === singleAbsUrl) continue;
        markProbing(candidateMaster);
        try {
          const resp = await origFetch(candidateMaster, { method: "GET", credentials: "omit" });
          if (resp && resp.ok) {
            const txt = await resp.text();
            if (txt && txt.includes("#EXT-X-STREAM-INF")) {
              notifyStream(resp.url || candidateMaster, txt);
              return;
            }
          }
        } catch {}
      }
    }

    // 2. Probe sibling resolution paths in parallel (e.g. /1080p/ -> /720p/, /480p/, /360p/)
    await Promise.all(
      STANDARD_HEIGHTS.filter((h) => h !== selfHeight).map(async (h) => {
        const siblingPath = path.slice(0, tokenIdx) + `${h}p` + path.slice(tokenIdx + tokenStr.length);
        const siblingUrl = parsed.origin + siblingPath + parsed.search;
        if (reportedUrls.has(siblingUrl)) return;
        markProbing(siblingUrl);
        try {
          const resp = await origFetch(siblingUrl, { method: "GET" });
          if (resp && resp.ok) {
            const txt = (await resp.text()).slice(0, 4096);
            if (txt.includes("#EXTM3U") && txt.includes("#EXTINF")) {
              reportedUrls.add(siblingUrl);
              broadcastPayload({
                __nahrStreamDetected: true,
                url: resp.url || siblingUrl,
                label: buildVariantLabel(h, null, null, durSec),
                height: h,
                mediaType: "hls",
                isMaster: false,
                origin: location.origin,
                referer: location.href
              });
            }
          }
        } catch {}
      })
    );
  }

  function notifyStream(rawUrl, textSample) {
    try {
      if (!rawUrl) return;
      const absUrl = new URL(rawUrl, location.href).href;
      if (!absUrl.startsWith("http")) return;
      if (/googlevideo\.com\/videoplayback/i.test(absUrl)) return;

      const isHlsBody = typeof textSample === "string" && textSample.includes("#EXTM3U");
      const isHlsUrl = /\.m3u8(\?|#|$)/i.test(absUrl);
      if (!isHlsBody && !isHlsUrl) return;

      const isMaster = typeof textSample === "string" && textSample.includes("#EXT-X-STREAM-INF");
      if (isMaster) {
        const variants = parseMasterPlaylist(textSample, absUrl);
        reportedUrls.add(absUrl);
        for (const v of variants) reportedUrls.add(v.url);

        // Mark sibling bases as already covered by this master playlist
        for (const v of variants) {
          const ms = [...v.url.matchAll(RES_TOKEN_RX)];
          if (ms.length > 0) probedSiblingBases.add(v.url.slice(0, ms[ms.length - 1].index));
        }

        broadcastPayload({
          __nahrStreamDetected: true,
          url: variants.length > 0 ? variants[0].url : absUrl,
          masterUrl: absUrl,
          label: variants.length > 0 ? variants[0].label : "HLS Master Stream (MP4)",
          height: variants.length > 0 ? variants[0].height : null,
          mediaType: "hls",
          isMaster: true,
          variants,
          origin: location.origin,
          referer: location.href
        });
        return;
      }

      if (reportedUrls.has(absUrl)) return;
      reportedUrls.add(absUrl);

      const height = extractHeightFromText(absUrl);
      const durSec = typeof textSample === "string" ? estimateDurationSec(textSample) : 0;
      const label = height ? buildVariantLabel(height, null, null, durSec) : "HLS Video Stream (MP4)";

      broadcastPayload({
        __nahrStreamDetected: true,
        url: absUrl,
        label,
        height: height || null,
        mediaType: "hls",
        isMaster: false,
        origin: location.origin,
        referer: location.href
      });

      if (height) {
        tryProbeSiblingsFromMainWorld(absUrl, height, durSec);
      }
    } catch {}
  }

  function scanJsonForStreams(text) {
    try {
      if (!text || text.length > 300000) return;
      if (!text.includes(".m3u8") && !text.includes("/hls/")) return;
      const urlRx = /https?:\/\/[^\s"'<>\\]+(?:\.m3u8|\/hls\/[^\s"'<>\\]+)[^\s"'<>\\]*/gi;
      for (const m of text.matchAll(urlRx)) {
        const candidate = m[0].replace(/\\+/g, "");
        if (/\.m3u8(\?|#|$)/i.test(candidate)) {
          notifyStream(candidate, "");
        }
      }
    } catch {}
  }

  // 1. Passive PerformanceObserver for fetch()/.m3u8 URLs (ignores non-2xx and our own sibling probes)
  try {
    if (typeof PerformanceObserver === "function") {
      const obs = new PerformanceObserver((list) => {
        try {
          resetIfPageChanged();
          for (const entry of list.getEntries()) {
            const name = entry && entry.name;
            if (!name || probingUrls.has(name)) continue;
            if (typeof entry.responseStatus === "number" && entry.responseStatus > 0 &&
                (entry.responseStatus < 200 || entry.responseStatus >= 300)) {
              continue;
            }
            if (/\.m3u8(\?|#|$)/i.test(name)) {
              notifyStream(name, "");
            }
          }
        } catch {}
      });
      obs.observe({ type: "resource", buffered: true });
    }
  } catch {}

  // 2. Passive XMLHttpRequest.open listener (used by hls.js & JWPlayer) without patching XHR.send
  const NON_STREAM_URL_RX = /^(chrome|chrome-extension|moz-extension|data|blob|about|javascript|file):/i;
  const STATIC_ASSET_RX = /\.(png|jpe?g|gif|webp|svg|ico|woff2?|ttf|eot|css|map)(\?|#|$)/i;
  const SCAN_CT_RX = /(json|javascript|mpegurl|m3u)/i;
  const origOpen = XMLHttpRequest.prototype.open;

  function onXhrLoad() {
    try {
      resetIfPageChanged();
      if (this.status && (this.status < 200 || this.status >= 300)) return;
      const finalUrl = this.responseURL || this.__nahrReqUrl || "";
      if (!finalUrl || NON_STREAM_URL_RX.test(finalUrl)) return;
      if (this.responseType === "" || this.responseType === "text") {
        const raw = typeof this.responseText === "string" ? this.responseText : "";
        const head = raw.slice(0, 512).replace(/^\uFEFF/, "");
        if (head.includes("#EXTM3U")) {
          notifyStream(finalUrl, raw.slice(0, 300000));
        } else if (raw.length <= 300000 && raw.includes(".m3u8")) {
          const ct = (this.getResponseHeader && this.getResponseHeader("content-type")) || "";
          if (SCAN_CT_RX.test(ct)) {
            scanJsonForStreams(raw);
          }
        }
      } else if (/\.m3u8(\?|#|$)/i.test(finalUrl)) {
        notifyStream(finalUrl, "");
      }
    } catch {}
  }

  XMLHttpRequest.prototype.open = function (method, url, ...rest) {
    try {
      this.removeEventListener("load", onXhrLoad);
      this.__nahrReqUrl = "";
      const urlStr = typeof url === "string" ? url : String(url || "");
      if (urlStr && !NON_STREAM_URL_RX.test(urlStr) && !STATIC_ASSET_RX.test(urlStr)) {
        this.__nahrReqUrl = urlStr;
        this.addEventListener("load", onXhrLoad, { once: true, passive: true });
      }
    } catch {}
    return origOpen.call(this, method, url, ...rest);
  };
})();
