// Nahr Download Manager — Browser Extension Background Service Worker (v1.4)
// Captures HLS (.m3u8 / disguised #EXTM3U) master & variant streams across all nested iframes,
// resolves multi-quality lists (4K / 1080p / 720p / 480p / 360p), preserves Referer & Origin headers
// for streaming CDNs (e.g. cinejoy.pk / lightspeed.st), and forwards user-selected quality to Nahr.

const NAHR_API = "http://127.0.0.1:36775";
const NATIVE_HOST_NAME = "com.nahr.downloader";
const ALARM_PING = "nahr-ping";
const ALARM_FALLBACK = "nahr-fallback";

let nahrEnabled = true;
let nahrConnected = false;
let bypassUntil = 0;
let launchingPromise = null;
let nativeLaunchCooldownUntil = 0;
let fallbackPollTimer = null;
let fallbackPollUntil = 0;
const browserOnlyHosts = new Set();
const bypassUrls = new Map(); // url -> expiresAtMs
const handledDownloadIds = new Set();

// Map<tabId, Array<{url, masterUrl, audioUrl, label, extension, fileSize, height, bandwidth, mediaType, isMaster, referer, origin}>>
const tabMedia = new Map();
// Map<tabId, {iframeUrl: string, timestamp: number}> when a <video> inside a subframe starts playing
const tabPlayingIframe = new Map();
// Map<tabId, string> tracking last non-hash URL per tab so SPA navigations clear stale media
const tabLastPageKey = new Map();
// Temporary cache of request headers by requestId: Map<requestId, {referer, origin}>
const reqHeadersCache = new Map();
// Pending filename promises resolved by chrome.downloads.onDeterminingFilename
const pendingFilenameResolvers = new Map(); // downloadId -> { resolve, filename }

// Media sniffing excludes 2-second HLS segments and subtitle fragments.
const MEDIA_SNIFF_EXCLUDED_PATTERNS = [
  /youtube\.com\/s\/search\/audio\//i,
  /googlevideo\.com\/videoplayback/i, // YouTube handled via clean watch URL + yt-dlp
  /gstatic\.com\/.*\/sounds\//i,
  /web\.whatsapp\.com\/res\/.*\.mp3/i,
  /doubleclick\.net|googlesyndication\.com/i,
  /\.(ts|m4s|aac|vtt|srt)(\?|$)/i
];

// Direct download interception MUST allow .ts, .aac, .vtt, .srt files users explicitly download.
const DOWNLOAD_EXCLUDED_PATTERNS = [
  /youtube\.com\/s\/search\/audio\//i,
  /googlevideo\.com\/videoplayback/i,
  /gstatic\.com\/.*\/sounds\//i,
  /doubleclick\.net|googlesyndication\.com/i
];

function isHttpUrl(url) {
  return typeof url === "string" && /^https?:\/\//i.test(url);
}

function getPageKey(url) {
  try {
    const u = new URL(url);
    return u.origin + u.pathname + u.search;
  } catch {
    return url || "";
  }
}

function sanitizeLabel(text, fallback = "Media Stream") {
  if (typeof text !== "string") return fallback;
  const cleaned = text.replace(/[\r\n\t]+/g, " ").trim();
  return cleaned ? cleaned.slice(0, 200) : fallback;
}

function pruneBypassUrls() {
  const now = Date.now();
  for (const [u, exp] of bypassUrls) {
    if (now >= exp) bypassUrls.delete(u);
  }
  while (bypassUrls.size > 200) {
    const first = bypassUrls.keys().next().value;
    bypassUrls.delete(first);
  }
}

let sessionPersistTimer = null;
function scheduleSessionPersist() {
  if (!chrome.storage?.session) return;
  if (sessionPersistTimer) return;
  sessionPersistTimer = setTimeout(() => {
    sessionPersistTimer = null;
    persistSessionState();
  }, 150);
}

function persistSessionState() {
  if (!chrome.storage?.session) return;
  pruneBypassUrls();
  const mediaObj = {};
  for (const [tid, list] of tabMedia) mediaObj[String(tid)] = list;
  const iframeObj = {};
  for (const [tid, info] of tabPlayingIframe) iframeObj[String(tid)] = info;
  const pageKeyObj = {};
  for (const [tid, key] of tabLastPageKey) pageKeyObj[String(tid)] = key;
  try {
    chrome.storage.session.set({
      nahrTabMedia: mediaObj,
      nahrTabPlayingIframe: iframeObj,
      nahrTabLastPageKey: pageKeyObj,
      nahrBypassUntil: bypassUntil,
      nahrBypassUrls: [...bypassUrls.entries()],
      nahrHandledIds: [...handledDownloadIds].slice(-300),
      nahrFallbackPollUntil: fallbackPollUntil
    });
  } catch {}
}

const sessionReady = new Promise((resolve) => {
  if (!chrome.storage?.session) {
    resolve();
    return;
  }
  chrome.storage.session.get(
    [
      "nahrTabMedia",
      "nahrTabPlayingIframe",
      "nahrTabLastPageKey",
      "nahrBypassUntil",
      "nahrBypassUrls",
      "nahrHandledIds",
      "nahrFallbackPollUntil"
    ],
    (res) => {
      if (!chrome.runtime.lastError && res) {
        if (res.nahrTabMedia && typeof res.nahrTabMedia === "object") {
          for (const [k, v] of Object.entries(res.nahrTabMedia)) {
            const tid = Number(k);
            if (!Number.isNaN(tid) && Array.isArray(v)) tabMedia.set(tid, v);
          }
        }
        if (res.nahrTabPlayingIframe && typeof res.nahrTabPlayingIframe === "object") {
          for (const [k, v] of Object.entries(res.nahrTabPlayingIframe)) {
            const tid = Number(k);
            if (!Number.isNaN(tid) && v) tabPlayingIframe.set(tid, v);
          }
        }
        if (res.nahrTabLastPageKey && typeof res.nahrTabLastPageKey === "object") {
          for (const [k, v] of Object.entries(res.nahrTabLastPageKey)) {
            const tid = Number(k);
            if (!Number.isNaN(tid) && typeof v === "string") tabLastPageKey.set(tid, v);
          }
        }
        if (typeof res.nahrBypassUntil === "number") bypassUntil = Math.max(bypassUntil, res.nahrBypassUntil);
        if (Array.isArray(res.nahrBypassUrls)) {
          const now = Date.now();
          for (const pair of res.nahrBypassUrls) {
            if (Array.isArray(pair) && typeof pair[0] === "string" && typeof pair[1] === "number" && pair[1] > now) {
              bypassUrls.set(pair[0], pair[1]);
            }
          }
        }
        if (Array.isArray(res.nahrHandledIds)) {
          for (const id of res.nahrHandledIds) handledDownloadIds.add(id);
        }
        if (typeof res.nahrFallbackPollUntil === "number") {
          fallbackPollUntil = Math.max(fallbackPollUntil, res.nahrFallbackPollUntil);
        }
      }
      resolve();
    }
  );
});

const RES_TOKEN_RX = /(?<=[\/_\-\.\?=])(2160|1440|1080|720|576|540|480|360|240)(p)?(?=[\/_\-\.\?&]|$)/gi;

function extractHeightFromUrl(str) {
  if (!str || typeof str !== "string") return null;
  const matches = [...str.matchAll(RES_TOKEN_RX)];
  if (matches.length === 0) return null;
  for (const m of matches) {
    if (m[2]) return parseInt(m[1], 10);
  }
  return parseInt(matches[matches.length - 1][1], 10);
}

function formatResHead(height) {
  if (!height || height <= 0) return null;
  const badge =
    height >= 2160 ? " 4K" : height >= 1440 ? " 2K" : height === 1080 ? " Full HD" : height === 720 ? " HD" : "";
  return `${height}p${badge}`;
}

const storageReady = new Promise((resolve) => {
  chrome.storage.local.get(["nahrEnabled", "nahrBrowserOnlyHosts"], (res) => {
    if (typeof res.nahrEnabled === "boolean") {
      nahrEnabled = res.nahrEnabled;
      updateBadge();
    }
    if (Array.isArray(res.nahrBrowserOnlyHosts)) {
      for (const h of res.nahrBrowserOnlyHosts) {
        if (typeof h === "string" && h) browserOnlyHosts.add(h.toLowerCase());
      }
    }
    resolve();
  });
});

function saveBrowserOnlyHosts() {
  chrome.storage.local.set({ nahrBrowserOnlyHosts: [...browserOnlyHosts] });
}

function getHostname(url) {
  try {
    return new URL(url).hostname.toLowerCase();
  } catch {
    return null;
  }
}

async function pollBrowserFallbacksOnce() {
  try {
    const resp = await fetch(`${NAHR_API}/fallbacks`, { method: "GET" });
    if (!resp.ok) return;
    const data = await resp.json();
    const items = Array.isArray(data?.items) ? data.items : [];
    for (const item of items) {
      if (!item?.url || !isHttpUrl(item.url)) continue;
      const host = (item.host || getHostname(item.url) || "").toLowerCase();
      if (host && item.rememberHost !== false) {
        browserOnlyHosts.add(host);
        saveBrowserOnlyHosts();
      }
      pruneBypassUrls();
      bypassUrls.set(item.url, Date.now() + 90000);
      persistSessionState();
      try {
        chrome.downloads.download({ url: item.url });
      } catch {}
    }
  } catch {}
}

function startFallbackWatcher(durationMs = 300000) {
  fallbackPollUntil = Math.max(fallbackPollUntil, Date.now() + durationMs);
  persistSessionState();
  if (chrome.alarms) {
    chrome.alarms.create(ALARM_FALLBACK, { periodInMinutes: 0.5 });
  }
  if (fallbackPollTimer) return;
  fallbackPollTimer = setInterval(async () => {
    await pollBrowserFallbacksOnce();
    if (Date.now() >= fallbackPollUntil) {
      clearInterval(fallbackPollTimer);
      fallbackPollTimer = null;
      if (chrome.alarms) chrome.alarms.clear(ALARM_FALLBACK);
    }
  }, 1500);
}

// ------------------------------------------------------------------ connection check & Native Messaging auto-launch

async function checkConnection() {
  try {
    const extId = chrome.runtime?.id ? `?extId=${encodeURIComponent(chrome.runtime.id)}` : "";
    const resp = await fetch(`${NAHR_API}/ping${extId}`, { method: "GET" });
    if (resp.ok) {
      const data = await resp.json();
      nahrConnected = data.status === "ok";
    } else {
      nahrConnected = false;
    }
  } catch {
    nahrConnected = false;
  }
  updateBadge();
  return nahrConnected;
}

function sendNativeHostMessage(payload) {
  return new Promise((resolve) => {
    if (!chrome.runtime?.sendNativeMessage) {
      resolve({ ok: false, error: "nativeMessaging unavailable" });
      return;
    }
    try {
      chrome.runtime.sendNativeMessage(NATIVE_HOST_NAME, payload, (response) => {
        if (chrome.runtime.lastError) {
          resolve({ ok: false, error: chrome.runtime.lastError.message || "native host error" });
          return;
        }
        resolve(response || { ok: false });
      });
    } catch (err) {
      resolve({ ok: false, error: err?.message || "nativeMessaging error" });
    }
  });
}

async function ensureNahrRunning() {
  if (await checkConnection()) {
    nativeLaunchCooldownUntil = 0;
    return true;
  }
  if (Date.now() < nativeLaunchCooldownUntil) return false;
  if (launchingPromise) return await launchingPromise;

  launchingPromise = (async () => {
    const res = await sendNativeHostMessage({ action: "ensureRunning" });
    if (res && res.ok) {
      nativeLaunchCooldownUntil = 0;
      return await checkConnection();
    }
    // Even if native host timed out early while Nahr was finishing startup, probe briefly
    for (let i = 0; i < 6; i++) {
      await new Promise((r) => setTimeout(r, 250));
      if (await checkConnection()) {
        nativeLaunchCooldownUntil = 0;
        return true;
      }
    }
    // Back off for 30s if Native Messaging failed (e.g. blocked by OS policy or app uninstalled)
    nativeLaunchCooldownUntil = Date.now() + 30000;
    return false;
  })();

  try {
    return await launchingPromise;
  } finally {
    launchingPromise = null;
  }
}

function updateBadge(tabId) {
  if (!nahrEnabled) {
    chrome.action.setBadgeText({ text: "OFF" });
    chrome.action.setBadgeBackgroundColor({ color: "#64748b" });
    // Clear any per-tab count badges so tabs don't stay stuck showing blue numbers while paused.
    if (chrome.tabs?.query) {
      chrome.tabs.query({}, (tabs) => {
        if (chrome.runtime.lastError || !Array.isArray(tabs)) return;
        for (const t of tabs) {
          if (t.id != null) {
            chrome.action.setBadgeText({ tabId: t.id, text: "OFF" });
            chrome.action.setBadgeBackgroundColor({ tabId: t.id, color: "#64748b" });
          }
        }
      });
    }
    return;
  }
  if (tabId != null) {
    const count = (tabMedia.get(tabId) || []).length;
    chrome.action.setBadgeText({ tabId, text: count > 0 ? String(count) : "" });
    if (count > 0) chrome.action.setBadgeBackgroundColor({ tabId, color: "#2563eb" });
  } else {
    chrome.action.setBadgeText({ text: "" });
    if (chrome.tabs?.query) {
      chrome.tabs.query({}, (tabs) => {
        if (chrome.runtime.lastError || !Array.isArray(tabs)) return;
        for (const t of tabs) {
          if (t.id != null) {
            const count = (tabMedia.get(t.id) || []).length;
            chrome.action.setBadgeText({ tabId: t.id, text: count > 0 ? String(count) : "" });
            if (count > 0) chrome.action.setBadgeBackgroundColor({ tabId: t.id, color: "#2563eb" });
          }
        }
      });
    }
  }
}

function broadcastEnabledState() {
  if (!chrome.tabs?.query) return;
  chrome.tabs.query({}, (tabs) => {
    if (chrome.runtime.lastError || !Array.isArray(tabs)) return;
    for (const t of tabs) {
      if (t.id != null) {
        chrome.tabs.sendMessage(t.id, { type: "nahrEnabledChanged", enabled: nahrEnabled }).catch(() => {});
      }
    }
  });
}

// Use chrome.alarms (MV3-safe across service worker suspension) instead of setInterval alone.
if (chrome.alarms) {
  chrome.alarms.create(ALARM_PING, { periodInMinutes: 1 });
  chrome.alarms.onAlarm.addListener(async (alarm) => {
    await Promise.all([storageReady, sessionReady]);
    if (alarm.name === ALARM_PING) {
      await checkConnection();
      if (nahrConnected) await pollBrowserFallbacksOnce();
    } else if (alarm.name === ALARM_FALLBACK) {
      await pollBrowserFallbacksOnce();
      if (Date.now() >= fallbackPollUntil) {
        chrome.alarms.clear(ALARM_FALLBACK);
      }
    }
  });
}

Promise.all([storageReady, sessionReady]).then(() => {
  checkConnection();
  if (Date.now() < fallbackPollUntil) {
    startFallbackWatcher(fallbackPollUntil - Date.now());
  }
});

// ------------------------------------------------------------------ send to Nahr desktop app

function resolveCookieStoreId(isIncognito) {
  return new Promise((resolve) => {
    if (!chrome.cookies?.getAllCookieStores) {
      resolve(null);
      return;
    }
    chrome.cookies.getAllCookieStores((stores) => {
      if (chrome.runtime.lastError || !Array.isArray(stores)) {
        resolve(null);
        return;
      }
      // In Chromium, default store is "0" and incognito store is "1" (or detected via tab ids).
      const target = isIncognito
        ? stores.find((s) => s.id !== "0")
        : stores.find((s) => s.id === "0") || stores[0];
      resolve(target ? target.id : null);
    });
  });
}

async function getCookiesHeader(url, isIncognito = false) {
  if (!url || !chrome.cookies?.getAll) return null;
  const storeId = await resolveCookieStoreId(Boolean(isIncognito));
  if (isIncognito && !storeId) return null; // Never fall back to regular profile cookies for Incognito tabs!

  return new Promise((resolve) => {
    try {
      const details = storeId ? { url, storeId } : { url };
      chrome.cookies.getAll(details, (cookies) => {
        if (chrome.runtime.lastError || !cookies || cookies.length === 0) {
          resolve(null);
          return;
        }
        resolve(cookies.map((c) => `${c.name}=${c.value}`).join("; "));
      });
    } catch {
      resolve(null);
    }
  });
}

async function postPromptToNahr(payload) {
  const resp = await fetch(`${NAHR_API}/prompt`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload)
  });
  if (!resp.ok) throw new Error(`Nahr returned HTTP ${resp.status}`);
  nahrConnected = true;
  updateBadge();
  return await resp.json();
}

async function sendToNahr(payload, isIncognito = false) {
  const enriched = { ...payload };
  if (!enriched.cookies && isHttpUrl(enriched.url)) {
    const cookieHeader = await getCookiesHeader(enriched.url, isIncognito);
    if (cookieHeader) enriched.cookies = cookieHeader;
  }

  try {
    return await postPromptToNahr(enriched);
  } catch (firstErr) {
    // If Nahr is closed, auto-launch it silently via Native Messaging (IDM-style) and retry immediately!
    const started = await ensureNahrRunning();
    if (!started) throw firstErr;
    return await postPromptToNahr(enriched);
  }
}

// ------------------------------------------------------------------ register detected stream(s) for a tab

function sortAndBroadcastTabMedia(tabId, list) {
  // Sort: known resolutions descending (2160 -> 1080 -> 720 -> 480 -> 360), then master playlists, then others
  list.sort((a, b) => {
    const ha = a.height || 0;
    const hb = b.height || 0;
    if (ha !== hb) return hb - ha;
    if (Boolean(a.isMaster) !== Boolean(b.isMaster)) return a.isMaster ? -1 : 1;
    return (b.bandwidth || 0) - (a.bandwidth || 0);
  });

  if (list.length > 20) list.length = 20;
  scheduleSessionPersist();
  updateBadge(tabId);
  chrome.tabs.sendMessage(tabId, { type: "nahrMediaUpdated", media: list }).catch(() => {});
}

function upsertSingleStream(list, entry) {
  if (!entry || !isHttpUrl(entry.url)) return;
  if (!entry.height) {
    entry.height = extractHeightFromUrl(entry.url) || extractHeightFromUrl(entry.label) || null;
  }
  if (entry.height && (!entry.label || entry.label.startsWith("HLS "))) {
    entry.label = `${formatResHead(entry.height)} (${(entry.extension || "mp4").toUpperCase()})`;
  }

  // Check if same URL or same HLS resolution height already exists
  const byUrlIdx = list.findIndex((x) => x.url === entry.url);
  if (byUrlIdx >= 0) {
    const prev = list[byUrlIdx];
    list[byUrlIdx] = {
      ...prev,
      ...entry,
      label: entry.label && !entry.label.startsWith("HLS ") ? entry.label : prev.label || entry.label,
      height: entry.height || prev.height || null,
      bandwidth: entry.bandwidth || prev.bandwidth || null,
      masterUrl: entry.masterUrl || prev.masterUrl || null,
      referer: entry.referer || prev.referer || null,
      origin: entry.origin || prev.origin || null
    };
    return;
  }

  if (entry.height && entry.mediaType === "hls") {
    const byHeightIdx = list.findIndex((x) => x.mediaType === "hls" && x.height === entry.height);
    if (byHeightIdx >= 0) {
      const prev = list[byHeightIdx];
      // Replace with newer stream unless both share the exact same masterUrl and the existing entry has higher bandwidth
      const sameMaster = entry.masterUrl && prev.masterUrl && entry.masterUrl === prev.masterUrl;
      if (!sameMaster || (entry.bandwidth || 0) >= (prev.bandwidth || 0)) {
        list[byHeightIdx] = {
          ...prev,
          ...entry,
          masterUrl: entry.masterUrl || prev.masterUrl || null,
          referer: entry.referer || prev.referer || null,
          origin: entry.origin || prev.origin || null
        };
      }
      return;
    }
  }

  list.push(entry);
}

function registerTabStream(tabId, entry) {
  if (tabId == null || tabId < 0 || !entry || !isHttpUrl(entry.url)) return;
  let list = tabMedia.get(tabId);
  if (!list) {
    list = [];
    tabMedia.set(tabId, list);
  }

  // If page-hook parsed a Master Playlist into multiple resolution variants, register all of them!
  if (Array.isArray(entry.variants) && entry.variants.length > 0) {
    const masterUrl = entry.masterUrl || entry.url;
    // Replace stale HLS variants from a previous master playlist (e.g., pre-roll ad -> main movie)
    for (let i = list.length - 1; i >= 0; i--) {
      if (
        list[i].url === masterUrl ||
        (!list[i].height && list[i].mediaType === "hls") ||
        (list[i].mediaType === "hls" && list[i].masterUrl && list[i].masterUrl !== masterUrl)
      ) {
        list.splice(i, 1);
      }
    }
    for (const v of entry.variants) {
      if (!v || !isHttpUrl(v.url)) continue;
      if (MEDIA_SNIFF_EXCLUDED_PATTERNS.some((rx) => rx.test(v.url))) continue;
      upsertSingleStream(list, {
        url: v.url,
        masterUrl,
        audioUrl: isHttpUrl(v.audioUrl) ? v.audioUrl : null,
        label: sanitizeLabel(v.label, "HLS Stream (MP4)"),
        extension: typeof v.extension === "string" && /^[a-z0-9]{2,5}$/i.test(v.extension) ? v.extension.toLowerCase() : "mp4",
        fileSize: null,
        height: v.height || extractHeightFromUrl(v.url) || null,
        bandwidth: v.bandwidth || null,
        mediaType: "hls",
        isMaster: false,
        referer: entry.referer || null,
        origin: entry.origin || null
      });
    }
    sortAndBroadcastTabMedia(tabId, list);
    return;
  }

  // If we already have resolved multi-height HLS variants in this tab, ignore generic height-less master placeholders
  const hasResolvedHeights = list.some((x) => x.mediaType === "hls" && x.height > 0);
  const entryHeight = entry.height || extractHeightFromUrl(entry.url);
  if (hasResolvedHeights && entry.mediaType === "hls" && !entryHeight && entry.isMaster) {
    // Store masterUrl on existing variants so C# fallback knows it
    for (const item of list) {
      if (item.mediaType === "hls" && !item.masterUrl) item.masterUrl = entry.url;
    }
    return;
  }

  upsertSingleStream(list, entry);
  sortAndBroadcastTabMedia(tabId, list);
}

// ------------------------------------------------------------------ webRequest header & stream capture

chrome.webRequest.onBeforeSendHeaders.addListener(
  (details) => {
    if (details.tabId < 0) return;
    let referer = null;
    let origin = null;
    for (const h of details.requestHeaders || []) {
      const n = h.name.toLowerCase();
      if (n === "referer") referer = h.value;
      else if (n === "origin") origin = h.value;
    }
    if (referer || origin) {
      reqHeadersCache.set(details.requestId, { referer, origin });
      if (reqHeadersCache.size > 800) {
        const firstKey = reqHeadersCache.keys().next().value;
        reqHeadersCache.delete(firstKey);
      }
    }
  },
  { urls: ["<all_urls>"] },
  ["requestHeaders", "extraHeaders"]
);

function formatBytes(bytes) {
  if (!bytes || bytes <= 0) return "";
  const mb = bytes / (1024 * 1024);
  return mb >= 1024 ? `${(mb / 1024).toFixed(1)} GB` : mb >= 1 ? `${mb.toFixed(1)} MB` : `${Math.round(bytes / 1024)} KB`;
}

function guessExtFromMime(mime, url) {
  if (mime) {
    const m = mime.toLowerCase();
    if (m.includes("mpegurl")) return "mp4";
    if (m.includes("mp4a") || m.includes("audio/mp4") || m.includes("aac") || m.includes("x-m4a")) return "m4a";
    if (m.includes("mp4")) return "mp4";
    if (m.includes("webm")) return "webm";
    if (m.includes("mpeg") || m.includes("mp3")) return "mp3";
    if (m.includes("ogg")) return "ogg";
    if (m.includes("wav")) return "wav";
    if (m.includes("matroska") || m.includes("mkv")) return "mkv";
  }
  try {
    const p = new URL(url).pathname;
    const dot = p.lastIndexOf(".");
    if (dot > -1 && p.length - dot <= 6) return p.slice(dot + 1).toLowerCase();
  } catch {}
  return null;
}

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    const cachedHdrs = reqHeadersCache.get(details.requestId) || {};
    reqHeadersCache.delete(details.requestId);

    // Reject non-GET (e.g. OPTIONS CORS preflight) and non-2xx (e.g. 404/403 sibling probes)!
    if (details.method !== "GET" || details.statusCode < 200 || details.statusCode >= 300) return;
    if (details.tabId < 0 || !isHttpUrl(details.url)) return;
    if (MEDIA_SNIFF_EXCLUDED_PATTERNS.some((rx) => rx.test(details.url))) return;

    let contentType = "";
    let headerContentLength = 0;
    let rangeTotalLength = 0;
    for (const h of details.responseHeaders || []) {
      const name = h.name.toLowerCase();
      if (name === "content-type") contentType = (h.value || "").toLowerCase();
      else if (name === "content-length") headerContentLength = parseInt(h.value || "0", 10) || 0;
      else if (name === "content-range" && h.value) {
        const m = /\/(\d+)$/.exec(h.value);
        if (m) rangeTotalLength = parseInt(m[1], 10) || rangeTotalLength;
      }
    }
    // On 206 Partial Content, Content-Range total size MUST take precedence over chunk Content-Length!
    const contentLength = rangeTotalLength > 0 ? rangeTotalLength : headerContentLength;

    const isHls =
      /\.m3u8(\?|#|$)/i.test(details.url) ||
      contentType.includes("mpegurl") ||
      contentType.includes("apple.mpegurl");

    if (isHls) {
      const urlHeight = extractHeightFromUrl(details.url);
      // A URL with a resolution folder/token (e.g. "/1080p/playlist.m3u8") is a resolution variant, NOT a master playlist!
      const isMaster = !urlHeight && /master/i.test(details.url);
      const label = urlHeight
        ? `${formatResHead(urlHeight)} (MP4)`
        : isMaster
          ? "HLS Master Stream (Multi-Quality)"
          : "HLS Video Stream (MP4)";

      registerTabStream(details.tabId, {
        url: details.url,
        masterUrl: isMaster ? details.url : null,
        label,
        extension: "mp4",
        fileSize: null,
        height: urlHeight || null,
        mediaType: "hls",
        isMaster,
        referer: cachedHdrs.referer || details.initiator || null,
        origin: cachedHdrs.origin || details.initiator || null
      });
      return;
    }

    const isVideo = contentType.startsWith("video/") && !contentType.includes("mp2t");
    const isAudio = contentType.startsWith("audio/") && !contentType.includes("mpegurl");
    if (!isVideo && !isAudio) return;

    // Skip tiny UI notification clips (< 200 KB)
    if (contentLength > 0 && contentLength < 200 * 1024) return;

    const ext = guessExtFromMime(contentType, details.url) || (isAudio ? "mp3" : "mp4");
    const sizeLabel = formatBytes(contentLength);
    const urlHeight = isVideo ? extractHeightFromUrl(details.url) : null;
    const kindLabel = isAudio ? "Audio" : urlHeight ? formatResHead(urlHeight) : "Video";

    registerTabStream(details.tabId, {
      url: details.url,
      label: `${kindLabel} (${ext.toUpperCase()}${sizeLabel ? " · " + sizeLabel : ""})`,
      extension: ext,
      fileSize: contentLength > 0 ? contentLength : null,
      height: urlHeight || null,
      mediaType: isAudio ? "audio" : "video",
      isMaster: false,
      referer: cachedHdrs.referer || details.initiator || null,
      origin: cachedHdrs.origin || details.initiator || null
    });
  },
  { urls: ["<all_urls>"] },
  ["responseHeaders"]
);

chrome.tabs.onRemoved.addListener((tabId) => {
  tabMedia.delete(tabId);
  tabPlayingIframe.delete(tabId);
  tabLastPageKey.delete(tabId);
  scheduleSessionPersist();
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  let shouldClear = false;
  if (changeInfo.status === "loading") {
    shouldClear = true;
  } else if (changeInfo.url) {
    const nextKey = getPageKey(changeInfo.url);
    const prevKey = tabLastPageKey.get(tabId);
    if (nextKey !== prevKey) {
      shouldClear = true;
      tabLastPageKey.set(tabId, nextKey);
    }
  }
  if (shouldClear) {
    if (tab?.url) tabLastPageKey.set(tabId, getPageKey(tab.url));
    tabMedia.delete(tabId);
    tabPlayingIframe.delete(tabId);
    scheduleSessionPersist();
    updateBadge(tabId);
  }
});

// ------------------------------------------------------------------ download interception

// Capture the server's Content-Disposition filename when Chrome determines it.
if (chrome.downloads?.onDeterminingFilename) {
  chrome.downloads.onDeterminingFilename.addListener((downloadItem, suggest) => {
    const entry = pendingFilenameResolvers.get(downloadItem.id);
    if (entry) {
      entry.filename = downloadItem.filename || null;
      if (entry.resolve) {
        entry.resolve(entry.filename);
        entry.resolve = null;
      }
    }
    suggest();
  });
}

function waitForDeterminedFilename(downloadId, timeoutMs = 280) {
  const existing = pendingFilenameResolvers.get(downloadId);
  if (existing && existing.filename) return Promise.resolve(existing.filename);
  return new Promise((resolve) => {
    const entry = existing || { resolve: null, filename: null };
    pendingFilenameResolvers.set(downloadId, entry);
    const timer = setTimeout(() => {
      pendingFilenameResolvers.delete(downloadId);
      resolve(entry.filename);
    }, timeoutMs);
    entry.resolve = (name) => {
      clearTimeout(timer);
      pendingFilenameResolvers.delete(downloadId);
      resolve(name);
    };
  });
}

function isUrlBypassed(downloadItem) {
  pruneBypassUrls();
  const candidates = [downloadItem.finalUrl, downloadItem.url].filter(Boolean);
  for (const u of candidates) {
    const exp = bypassUrls.get(u);
    if (exp && Date.now() < exp) {
      bypassUrls.delete(u);
      persistSessionState();
      return true;
    }
  }
  return false;
}

function isHostBrowserOnly(downloadItem, activeTabUrl) {
  const hosts = [
    getHostname(downloadItem.finalUrl),
    getHostname(downloadItem.url),
    getHostname(downloadItem.referrer),
    getHostname(activeTabUrl)
  ].filter(Boolean);
  return hosts.some((h) => browserOnlyHosts.has(h));
}

chrome.downloads.onCreated.addListener(async (downloadItem) => {
  // CRITICAL: On browser startup, Chrome replays historical completed/interrupted downloads through
  // downloads.onCreated. Ignore anything that is not a brand-new, currently in-progress download!
  if (!downloadItem || downloadItem.state !== "in_progress") return;
  if (downloadItem.endTime) return;
  if (downloadItem.startTime) {
    const startedMs = Date.parse(downloadItem.startTime);
    if (!Number.isNaN(startedMs) && Date.now() - startedMs > 30000) return;
  }

  await Promise.all([storageReady, sessionReady]);

  if (downloadItem.id != null) {
    if (handledDownloadIds.has(downloadItem.id)) return;
    handledDownloadIds.add(downloadItem.id);
    if (handledDownloadIds.size > 500) {
      const firstId = handledDownloadIds.values().next().value;
      handledDownloadIds.delete(firstId);
    }
    scheduleSessionPersist();
  }

  if (!nahrEnabled) return;
  if (downloadItem.byExtensionId && downloadItem.byExtensionId === chrome.runtime.id) return;
  if (Date.now() < bypassUntil) return;

  const url = downloadItem.finalUrl || downloadItem.url;
  if (!isHttpUrl(url)) return;
  if (DOWNLOAD_EXCLUDED_PATTERNS.some((rx) => rx.test(url))) return;
  if (isUrlBypassed(downloadItem)) return;

  let activeTabUrl = null;
  if (chrome.tabs?.query) {
    try {
      const tabs = await chrome.tabs.query({ active: true, currentWindow: true });
      const candidate = tabs?.[0]?.url;
      if (isHttpUrl(candidate)) activeTabUrl = candidate;
    } catch {}
  }

  if (isHostBrowserOnly(downloadItem, activeTabUrl)) return;

  // Pause Chrome's download immediately (never cancel/erase before Nahr confirms acceptance!),
  // so small files don't double-download during cold start and failures cleanly resume in Chrome.
  let pausedByUs = false;
  try {
    await chrome.downloads.pause(downloadItem.id);
    pausedByUs = true;
  } catch {}

  const fallbackReferrer = isHttpUrl(downloadItem.referrer) ? downloadItem.referrer : activeTabUrl;
  let determinedName = downloadItem.filename || null;
  if (!determinedName) {
    determinedName = await waitForDeterminedFilename(downloadItem.id, 260);
  }

  try {
    const alive = (await checkConnection()) || (await ensureNahrRunning());
    if (!alive) {
      if (pausedByUs) {
        try { await chrome.downloads.resume(downloadItem.id); } catch {}
      }
      return;
    }

    await sendToNahr(
      {
        url,
        filename: determinedName ? determinedName.split(/[/\\]/).pop() : null,
        referrer: fallbackReferrer,
        userAgent: navigator.userAgent,
        mimeType: downloadItem.mime || null,
        fileSize: downloadItem.totalBytes > 0 ? downloadItem.totalBytes : null,
        mediaType: "file",
        fromBrowserInterception: true
      },
      Boolean(downloadItem.incognito)
    );

    // Only cancel & erase Chrome's download AFTER Nahr accepted it.
    try {
      await chrome.downloads.cancel(downloadItem.id);
    } catch {}
    try {
      await chrome.downloads.erase({ id: downloadItem.id });
    } catch {}

    startFallbackWatcher(300000);
  } catch (err) {
    console.error("[Nahr] Failed to hand off download, resuming in Chrome:", err);
    if (pausedByUs) {
      try { await chrome.downloads.resume(downloadItem.id); } catch {}
    }
  }
});

// ------------------------------------------------------------------ message handling

function buildStatusPayload(tabId, tabUrl) {
  const detected = tabId != null ? tabMedia.get(tabId) || [] : [];
  const bypassSecondsLeft = Math.max(0, Math.ceil((bypassUntil - Date.now()) / 1000));
  const siteHost = getHostname(tabUrl || "");
  const isBrowserOnlyHost = !!(siteHost && browserOnlyHosts.has(siteHost));
  return {
    enabled: nahrEnabled,
    connected: nahrConnected,
    detectedMedia: detected,
    bypassSecondsLeft,
    siteHost,
    isBrowserOnlyHost
  };
}

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (msg.type === "iframeVideoPlaying") {
    sessionReady.then(() => {
      const tabId = sender.tab?.id;
      if (tabId != null) {
        const info = { iframeUrl: isHttpUrl(msg.iframeUrl) ? msg.iframeUrl : sender.url || "", timestamp: Date.now() };
        tabPlayingIframe.set(tabId, info);
        scheduleSessionPersist();
        chrome.tabs
          .sendMessage(tabId, {
            type: "nahrIframeVideoPlaying",
            iframeUrl: info.iframeUrl,
            media: tabMedia.get(tabId) || []
          })
          .catch(() => {});
      }
      sendResponse({ ok: true });
    });
    return true;
  }

  if (msg.type === "streamDetectedFromHook") {
    sessionReady.then(() => {
      const tabId = sender.tab?.id;
      if (tabId != null && msg.stream && isHttpUrl(msg.stream.url)) {
        if (!MEDIA_SNIFF_EXCLUDED_PATTERNS.some((rx) => rx.test(msg.stream.url))) {
          registerTabStream(tabId, {
            url: msg.stream.url,
            masterUrl: isHttpUrl(msg.stream.masterUrl)
              ? msg.stream.masterUrl
              : msg.stream.isMaster
                ? msg.stream.url
                : null,
            label: sanitizeLabel(
              msg.stream.label,
              msg.stream.isMaster ? "HLS Master Stream (Multi-Quality MP4)" : "HLS Stream (MP4)"
            ),
            extension: "mp4",
            fileSize: null,
            height: Number.isFinite(msg.stream.height) ? msg.stream.height : extractHeightFromUrl(msg.stream.url) || null,
            mediaType: "hls",
            isMaster: Boolean(msg.stream.isMaster),
            variants: Array.isArray(msg.stream.variants) ? msg.stream.variants : null,
            referer: isHttpUrl(msg.stream.referer) ? msg.stream.referer : sender.url || null,
            origin: typeof msg.stream.origin === "string" ? msg.stream.origin : null
          });
        }
      }
      sendResponse({ ok: true });
    });
    return true;
  }

  if (msg.type === "getStatus") {
    Promise.all([storageReady, sessionReady]).then(() => {
      const tabId = msg.tabId ?? sender.tab?.id;
      const tabUrl = msg.tabUrl || sender.tab?.url || "";
      sendResponse(buildStatusPayload(tabId, tabUrl));
    });
    return true;
  }

  if (msg.type === "toggle") {
    Promise.all([storageReady, sessionReady]).then(() => {
      nahrEnabled = !nahrEnabled;
      chrome.storage.local.set({ nahrEnabled });
      updateBadge();
      broadcastEnabledState();
      const tabId = msg.tabId ?? sender.tab?.id;
      const tabUrl = msg.tabUrl || sender.tab?.url || "";
      sendResponse(buildStatusPayload(tabId, tabUrl));
    });
    return true;
  }

  if (msg.type === "checkConnection") {
    Promise.all([storageReady, sessionReady, checkConnection()]).then(() => {
      const tabId = msg.tabId ?? sender.tab?.id;
      const tabUrl = msg.tabUrl || sender.tab?.url || "";
      sendResponse(buildStatusPayload(tabId, tabUrl));
    });
    return true;
  }

  if (msg.type === "toggleSiteBrowserOnly") {
    storageReady.then(() => {
      const host = (msg.host || "").toLowerCase();
      if (host) {
        if (browserOnlyHosts.has(host)) browserOnlyHosts.delete(host);
        else browserOnlyHosts.add(host);
        saveBrowserOnlyHosts();
      }
      sendResponse({ ok: true, siteHost: host, isBrowserOnlyHost: !!(host && browserOnlyHosts.has(host)) });
    });
    return true;
  }

  if (msg.type === "altBypass") {
    sessionReady.then(() => {
      bypassUntil = Date.now() + 4000;
      persistSessionState();
      sendResponse({ ok: true });
    });
    return true;
  }

  if (msg.type === "bypassTemporary") {
    sessionReady.then(() => {
      const ms = typeof msg.ms === "number" && msg.ms > 0 ? Math.min(msg.ms, 300000) : 30000;
      bypassUntil = Date.now() + ms;
      persistSessionState();
      sendResponse({ ok: true, bypassSecondsLeft: Math.ceil(ms / 1000) });
    });
    return true;
  }

  if (msg.type === "getTabMedia") {
    Promise.all([storageReady, sessionReady]).then(() => {
      const tabId = sender.tab?.id ?? msg.tabId;
      sendResponse({
        enabled: nahrEnabled,
        media: tabId != null ? tabMedia.get(tabId) || [] : [],
        playingIframe: tabId != null ? tabPlayingIframe.get(tabId) || null : null
      });
    });
    return true;
  }

  if (msg.type === "downloadWithNahr") {
    Promise.all([storageReady, sessionReady]).then(async () => {
      const tabId = sender.tab?.id ?? msg.tabId;
      const sniffed = tabId != null ? tabMedia.get(tabId) || [] : [];
      const playingIframe = tabId != null ? tabPlayingIframe.get(tabId) : null;
      const payload = { ...msg.payload, userAgent: navigator.userAgent };

      let isIncognito = Boolean(sender.tab?.incognito);
      if (!sender.tab && tabId != null && chrome.tabs?.get) {
        try {
          const tab = await chrome.tabs.get(tabId);
          isIncognito = Boolean(tab?.incognito);
        } catch {}
      }

      if (payload.mediaType !== "youtube" && payload.mediaType !== "playlist") {
        if (sniffed.length > 0) {
          const exactMatch = payload.selectedQualityUrl
            ? sniffed.find((s) => s.url === payload.selectedQualityUrl)
            : null;
          const chosenSniffed =
            exactMatch ||
            (payload.preferredQualityKey &&
              sniffed.find((s) => String(s.height) === String(payload.preferredQualityKey))) ||
            sniffed[0];

          // Only replace an explicit http(s) URL when the user selected that sniffed stream (never clobber an explicit DOM <video> choice).
          if (!isHttpUrl(payload.url) || exactMatch) {
            payload.url = chosenSniffed.url;
            payload.masterUrl = chosenSniffed.masterUrl || payload.masterUrl || null;
            payload.mediaType = chosenSniffed.mediaType;
            payload.referrer = chosenSniffed.referer || payload.referrer;
            payload.origin = chosenSniffed.origin || payload.origin;
          }

          if (!payload.qualities || payload.qualities.length === 0) {
            payload.qualities = sniffed.map((s) => ({
              label: s.label,
              url: s.url,
              audioUrl: s.audioUrl || null,
              extension: s.extension,
              fileSize: s.fileSize,
              height: s.height || null,
              bandwidth: s.bandwidth || null
            }));
          }
        } else if (!isHttpUrl(payload.url)) {
          payload.url = (playingIframe && playingIframe.iframeUrl) || payload.pageUrl || sender.tab?.url || "";
          payload.mediaType = "ytdlp";
        }
      }

      const topTitle = sender.tab?.title
        ? sender.tab.title.replace(/\s*[-|–]\s*(Watch|Free|Online|YouTube).*$/i, "").trim()
        : null;
      if (topTitle && (!payload.pageTitle || payload.pageTitle === "media" || payload.pageTitle.length < 3)) {
        payload.pageTitle = topTitle;
      }

      try {
        await sendToNahr(payload, isIncognito);
        sendResponse({ ok: true });
      } catch (err) {
        sendResponse({ ok: false, error: err.message || "Nahr is not running" });
      }
    });
    return true;
  }
});
