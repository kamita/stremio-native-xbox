using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StremioCommunity.Core;
using StremioCommunity.Models;
using Windows.Data.Json;
using Windows.Web.Http;

namespace StremioCommunity.Core
{
    /// <summary>
    /// Client for the Stremio addon ecosystem (v3). The legacy central API
    /// (api.stremio.com/v1) is gone; today's web builds its UI out of several
    /// official addons. We query the same ones the web uses:
    ///
    ///   Cinemeta          https://v3-cinemeta.strem.io
    ///                       → /catalog/{type}/{id}.json  (list of category tabs)
    ///                       → /catalog/{type}/{id}.json?skip&limit (paged metas)
    ///                       → /meta/{type}/{id}.json     (wrapped in {"meta": {...}})
    ///   WatchHub          https://watchhub.strem.io
    ///                       → /stream/{type}/{id}.json   (Netflix/HBO/Amazon links)
    ///   Public Domain     https://caching.stremio.net/publicdomainmovies.now.sh
    ///                       → /stream/{type}/{id}.json   (direct HTTP streams)
    ///   OpenSubtitles v3  https://opensubtitles-v3.strem.io
    ///                       → /subtitles/{type}/{id}.json
    ///
    /// Ids no longer carry the "bt:" prefix (the web uses bare "tt0111161"),
    /// so this client normalises both shapes.
    /// </summary>
    public sealed class StremioApiClient
    {
        private const string CinemetaBase = "https://v3-cinemeta.strem.io";
        private const string WatchHubBase = "https://watchhub.strem.io";
        private const string PublicDomainBase = "https://caching.stremio.net/publicdomainmovies.now.sh";
        private const string OpenSubtitlesBase = "https://opensubtitles-v3.strem.io";
        private const string TorrentioBase = "https://torrentio.strem.fun";
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan DebridStreamTimeout = TimeSpan.FromSeconds(25); // first debrid hit is slow (token → link)

        /// <summary>
        /// Builds the Torrentio base for the configured debrid provider. Returns null when no
        /// debrid token is set (Torrentio without debrid returns raw torrents the native player
        /// can't stream, so it's skipped). Segments are pipe-separated, matching Torrentio's
        /// install-URL scheme.
        /// </summary>
        private static string BuildTorrentioBase()
        {
            if (!CommunitySettings.DebridConfigured)
            {
                return null;
            }

            var provider = CommunitySettings.DebridProviders[CommunitySettings.DebridProviderIndex];
            var apiKey = CommunitySettings.DebridApiKey.Trim();
            var segments = new List<string> { provider + "=" + apiKey };

            var quality = CommunitySettings.DebridQualityValues[CommunitySettings.DebridQualityIndex];
            if (!string.IsNullOrEmpty(quality))
            {
                segments.Add("qualityfilter=" + quality);
            }

            if (CommunitySettings.DebridAutoBuffering)
            {
                segments.Add("autoBuffering=1");
            }

            return TorrentioBase + "/" + string.Join("|", segments);
        }

        private static readonly object ClientLock = new object();
        private static HttpClient _client;

        private static readonly object _catalogLock = new object();
        private static readonly Dictionary<string, IReadOnlyList<CatalogEntry>> _catalogCache
            = new Dictionary<string, IReadOnlyList<CatalogEntry>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Strips a legacy "bt:" id prefix so "bt:tt0111161" and "tt0111161" behave the same.</summary>
        internal static string NormalizeId(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return string.Empty;
            }

            return id.StartsWith("bt:", StringComparison.Ordinal) ? id.Substring(3) : id;
        }

        /// <summary>An entry in a catalog row (the Home page's categories).</summary>
        public sealed class CatalogEntry
        {
            /// <summary>Category id within the type (e.g. "top", "trending", "new").</summary>
            public string Id { get; set; }

            /// <summary>Display name shown on the category tab (e.g. "Top 100", "Trending").</summary>
            public string Name { get; set; }
        }

        /// <summary>One page of a catalog: the entries found plus a cursor for the next page.</summary>
        public sealed class CatalogPage
        {
            /// <summary>Meta entries on this page (may be empty).</summary>
            public IReadOnlyList<StremioMeta> Metas { get; set; } = new List<StremioMeta>();

            /// <summary>"skip" offset to pass to the next call to get more (null when done).</summary>
            public int? NextSkip { get; set; }
        }

        /// <summary>A stream row: the stream plus optional addon metadata.</summary>
        public sealed class StreamRow
        {
            /// <summary>The parsed stream.</summary>
            public StremioStream Stream { get; set; }

            /// <summary>Source: "stremio" or an addon name.</summary>
            public string Name { get; set; } = "stremio";
        }

        /// <summary>Subtitle list result: sources sorted (preferred language first) and capped.</summary>
        public sealed class SubtitleResult
        {
            /// <summary>The collected subtitle sources (stream first, then addons).</summary>
            public IReadOnlyList<SubtitleSource> Subtitles { get; set; } = new List<SubtitleSource>();
        }

        private static HttpClient Client
        {
            get
            {
                lock (ClientLock)
                {
                    if (_client == null)
                    {
                        // Windows.Web.Http.HttpClient has no Timeout property on this platform;
                        // the per-request timeout is enforced in GetJsonObjectAsync via Task.WhenAny.
                        _client = new HttpClient();
                    }

                    return _client;
                }
            }
        }

        // ---- Core API ----------------------------------------------------------------------

        /// <summary>
        /// The legacy account profile API (GET /v1/profile.json) no longer exists. The app
        /// does not require a Stremio account — catalog, meta, streams and subtitles all come
        /// from the public addons — so we return an empty (guest) profile. Language preferences
        /// still come from <see cref="CommunitySettings"/> on the device.
        /// </summary>
        public Task<StremioProfile> GetProfileAsync()
        {
            return Task.FromResult<StremioProfile>(new StremioProfile { Account = string.Empty });
        }

        /// <summary>
        /// Lists the available categories for a type. Today's Cinemeta does not expose a
        /// per-type "catalog list" endpoint; the list lives in the addon's <c>manifest.json</c>
        /// (the <c>catalogs</c> array, filtered by <c>type</c>). We cache it for the app's
        /// lifetime.
        /// </summary>
        public async Task<IReadOnlyList<CatalogEntry>> GetCatalogEntriesAsync(string type)
        {
            var entries = new List<CatalogEntry>();
            lock (_catalogLock)
            {
                if (_catalogCache.TryGetValue(type, out var cached))
                {
                    return cached;
                }
            }

            var json = await GetJsonObjectAsync(CinemetaBase + "/manifest.json");
            if (json == null || !json.TryGetValue("catalogs", out var catalogs) || catalogs.ValueType != JsonValueType.Array)
            {
                return entries;
            }

            foreach (var value in catalogs.GetArray())
            {
                if (value.ValueType != JsonValueType.Object)
                {
                    continue;
                }

                var entryJson = value.GetObject();
                if (!string.Equals(entryJson.GetNamedString("type", string.Empty), type, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip non-browsable catalogs (last-videos / calendar-videos need extra params we don't send).
                var id = entryJson.GetNamedString("id", string.Empty);
                if (id.Length == 0 || id == "last-videos" || id == "calendar-videos")
                {
                    continue;
                }

                entries.Add(new CatalogEntry { Id = id, Name = entryJson.GetNamedString("name", id) });
            }

            lock (_catalogLock)
            {
                _catalogCache[type] = entries;
            }

            return entries;
        }

        /// <summary>
        /// Gets a page of metas from <c>/v1/catalog/{type}/{id}.json?skip={skip}&amp;limit={limit}</c>.
        /// </summary>
        public async Task<CatalogPage> GetCatalogPageAsync(string type, string catalogId, int skip, int limit)
        {
            var page = new CatalogPage();
            var url = string.Format("{0}/catalog/{1}/{2}.json?skip={3}&limit={4}",
                CinemetaBase, type, catalogId, skip, limit);
            var json = await GetJsonObjectAsync(url);
            if (json == null || !json.TryGetValue("metas", out var metas) || metas.ValueType != JsonValueType.Array)
            {
                return page;
            }

            var list = new List<StremioMeta>();
            foreach (var value in metas.GetArray())
            {
                if (value.ValueType != JsonValueType.Object)
                {
                    continue;
                }

                var metaJson = value.GetObject();
                var metaId = metaJson.GetNamedString("id", string.Empty);
                if (metaId.Length == 0)
                {
                    continue;
                }

                list.Add(StremioMeta.FromJson(metaJson, type, metaId));
            }

            page.Metas = list;
            page.NextSkip = list.Count == limit ? skip + limit : (int?)null;
            return page;
        }

        /// <summary>Gets full meta detail for a title or an episode (videos included for series).</summary>
        public async Task<StremioMeta> GetMetaAsync(string type, string id)
        {
            var parts = (id ?? string.Empty).Trim().Split(' ');
            if (parts.Length == 0)
            {
                return null;
            }

            // The meta endpoint always keys on the base (first) id, normalised to drop "bt:".
            var metaId = NormalizeId(parts[0]);
            var json = await GetJsonObjectAsync(CinemetaBase + "/meta/" + type + "/" + metaId + ".json");
            if (json == null)
            {
                return null;
            }

            // v3 wraps the object in {"meta": {...}}; fall back to the bare object if present.
            if (json.TryGetValue("meta", out var wrapped) && wrapped.ValueType == JsonValueType.Object)
            {
                return StremioMeta.FromJson(wrapped.GetObject(), type, id);
            }

            return StremioMeta.FromJson(json, type, id);
        }

        /// <summary>
        /// Gets all stream rows for a title/episode: Stremio's core streams first, then each
        /// addon's streams (from the profile's addons) — same union as the old shell.js.
        /// </summary>
        public async Task<IReadOnlyList<StreamRow>> GetStreamsAsync(StremioProfile profile, string type, string id)
        {
            var rows = new List<StreamRow>();
            var metaId = NormalizeId((id ?? string.Empty).Trim());
            if (metaId.Length == 0)
            {
                return rows;
            }

            // Debrid first (if configured): Torrentio with a valid token returns direct HTTP
            // URLs the native player can stream — this is the main playback path. With an
            // invalid token Torrentio returns a "failed_access_v3.mp4" URL instead, which we
            // detect and skip so the user falls through to the fallback sources instead of
            // playing an error explainer.
            var torrentioBase = BuildTorrentioBase();
            FileLog.Write("info", torrentioBase == null
                ? "Debrid: NO configurado — se usan solo las fuentes fallback"
                : "Debrid: base " + torrentioBase.Replace(CommunitySettings.DebridApiKey.Trim(), "****"));
            if (torrentioBase != null)
            {
                var debridName = CommunitySettings.DebridProviderLabels[CommunitySettings.DebridProviderIndex];
                var debridUrl = torrentioBase + "/stream/" + type + "/" + metaId + ".json";
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var debrid = await GetRawStreamsAsync(debridUrl, DebridStreamTimeout);
                    var kept = 0;
                    var noUrl = 0;
                    var failedAccess = 0;
                    var firstFailedAccessUrl = string.Empty;
                    foreach (var stream in debrid)
                    {
                        if (string.IsNullOrEmpty(stream.Url))
                        {
                            noUrl++;
                            continue;
                        }

                        var urlLower = stream.Url.ToLowerInvariant();
                        if (urlLower.Contains("failed_access") || urlLower.Contains("error_v3"))
                        {
                            failedAccess++;
                            if (firstFailedAccessUrl.Length == 0)
                            {
                                firstFailedAccessUrl = stream.Url;
                            }
                            continue; // Torrentio's "invalid token" placeholder stream.
                        }

                        rows.Add(new StreamRow { Stream = stream, Name = debridName });
                        kept++;
                    }

                    FileLog.Write(kept > 0 ? "info" : "warn", string.Format(
                        "Debrid {0}: {1} streams (kept {2}, sin URL {3}, failed_access {4}) en {5} ms{6}",
                        debridName, debrid.Count, kept, noUrl, failedAccess, sw.ElapsedMilliseconds,
                        failedAccess > 0 && firstFailedAccessUrl.Length > 0 ? " — ejemplo: " + firstFailedAccessUrl : string.Empty));
                }
                catch (Exception dex)
                {
                    FileLog.Write("warn", "Debrid " + debridName + " falló tras " + sw.ElapsedMilliseconds + " ms: " + dex.GetType().Name + " " + dex.Message);
                }
            }

            // Fallback sources (no debrid / title not on the debrid): Public Domain direct
            // streams first, then WatchHub service links (opened in the browser).
            var streamSources = new[]
            {
                new { Name = "Public Domain", Base = PublicDomainBase },
                new { Name = "WatchHub", Base = WatchHubBase },
            };

            foreach (var source in streamSources)
            {
                foreach (var stream in await GetRawStreamsAsync(source.Base + "/stream/" + type + "/" + metaId + ".json"))
                {
                    rows.Add(new StreamRow { Stream = stream, Name = source.Name });
                }
            }

            return rows;
        }

        // ---- Subtitle collection (ported from shell.js collectSubtitles) -------------------

        private const int SubtitleTimeoutSeconds = 4;
        private const int MaxSubtitles = 20; // the native player downloads each one when the file opens
        private const int MaxPerLanguage = 3;

        /// <summary>
        /// Collects subtitles for a stream: the stream's own subtitles first, then each addon
        /// that provides subtitles for the type/id, preferred language sorted to the top,
        /// capped at <see cref="MaxSubtitles"/> total and <see cref="MaxPerLanguage"/> per language
        /// (identical rules to the old shell.js <c>collectSubtitles</c>).
        /// </summary>
        public async Task<SubtitleResult> CollectSubtitlesAsync(StremioProfile profile, StremioStream stream, string type, string id)
        {
            var list = new List<SubtitleSource>(stream.Subtitles);

            // Subtitles come from the OpenSubtitles v3 addon (the web's default subtitle addon).
            var metaId = NormalizeId((id ?? string.Empty).Trim());
            if (metaId.Length > 0)
            {
                const string subtitlesName = "OpenSubtitles";
                var url = OpenSubtitlesBase + "/subtitles/" + type + "/" + metaId + ".json";
                var json = await GetJsonObjectAsync(url, TimeSpan.FromSeconds(SubtitleTimeoutSeconds));
                if (json != null && json.TryGetValue("subtitles", out var subtitles) && subtitles.ValueType == JsonValueType.Array)
                {
                    foreach (var value in subtitles.GetArray())
                    {
                        if (value.ValueType != JsonValueType.Object)
                        {
                            continue;
                        }

                        var subJson = value.GetObject();
                        var subUrl = ReadStringOrNull(subJson, "url");
                        if (string.IsNullOrEmpty(subUrl))
                        {
                            continue;
                        }

                        var lang = ReadStringOrNull(subJson, "lang") ?? string.Empty;
                        list.Add(new SubtitleSource(subUrl, lang, (string.IsNullOrEmpty(lang) ? "?" : lang) + " (" + subtitlesName + ")"));
                    }
                }
            }

            var preferred = profile?.SubtitlesLanguage ?? string.Empty;
            if (!string.IsNullOrEmpty(preferred))
            {
                // Stable partition: preferred language first (matching shell.js's comparator).
                list.Sort((a, b) =>
                    (b.Language == preferred ? 1 : 0) - (a.Language == preferred ? 1 : 0));
            }

            var perLanguage = new Dictionary<string, int>();
            var picked = new List<SubtitleSource>();
            foreach (var subtitle in list)
            {
                var lang = string.IsNullOrEmpty(subtitle.Language) ? "" : subtitle.Language;
                int count;
                perLanguage.TryGetValue(lang, out count);
                if (count >= MaxPerLanguage)
                {
                    continue;
                }

                perLanguage[lang] = count + 1;
                picked.Add(subtitle);
                if (picked.Count >= MaxSubtitles)
                {
                    break;
                }
            }

            return new SubtitleResult { Subtitles = picked };
        }

        // ---- Addon helpers -------------------------------------------------------------------

        /// <summary>True when the addon serves the given meta type (empty types = all types).</summary>
        private static bool AddonCovers(StremioAddon addon, string type)
        {
            if (addon.Types.Count == 0)
            {
                return true;
            }

            foreach (var addonType in addon.Types)
            {
                if (string.Equals(addonType, type, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Turns "https://host/path/manifest.json" into "https://host/path".</summary>
        public static string StripManifestPath(string transportUrl)
        {
            if (transportUrl.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                return transportUrl.Substring(0, transportUrl.Length - "/manifest.json".Length);
            }

            return transportUrl;
        }

        // ---- HTTP / JSON plumbing --------------------------------------------------------------

        private Task<IReadOnlyList<StremioStream>> GetRawStreamsAsync(string url, TimeSpan? timeout = null)
        {
            return GetRawStreamsAsyncCore(url, timeout);
        }

        private async Task<IReadOnlyList<StremioStream>> GetRawStreamsAsyncCore(string url, TimeSpan? timeout)
        {
            var json = await GetJsonObjectAsync(url, timeout ?? RequestTimeout);
            if (json == null || !json.TryGetValue("streams", out var streams) || streams.ValueType != JsonValueType.Array)
            {
                return new List<StremioStream>();
            }

            var list = new List<StremioStream>();
            foreach (var value in streams.GetArray())
            {
                if (value.ValueType != JsonValueType.Object)
                {
                    continue;
                }

                list.Add(StremioStream.FromJson(value.GetObject()));
            }

            return list;
        }

        private async Task<JsonObject> GetJsonObjectAsync(string url, TimeSpan timeout = default)
        {
            var effective = timeout == default ? RequestTimeout : timeout;
            try
            {
                var client = Client;
                var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
                var send = client.SendRequestAsync(request).AsTask();
                if (await Task.WhenAny(send, Task.Delay(effective)) != send)
                {
                    // The request is abandoned; SendRequestAsync does not support CancellationTokens
                    // on this platform, so we simply stop waiting and drop the response when it arrives.
                    FileLog.Write("warn", "GET timed out: " + url);
                    return null;
                }

                using (var response = await send)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        FileLog.Write("warn", "HTTP " + (int)response.StatusCode + ": " + url);
                        return null;
                    }

                    var text = await ReadHttpContentAsString(response.Content);
                    return JsonObject.Parse(text);
                }
            }
            catch (Exception ex)
            {
                FileLog.Write("warn", "GET failed " + url + ": [" + ex.GetType().Name + "] HResult=0x" + ex.HResult.ToString("X8") + " — " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Reads an <see cref="IHttpContent"/> as a UTF-8 string via <c>ReadAsInputStreamAsync</c>,
        /// copying each <c>IBuffer</c> block through a <c>DataReader</c> (avoids IBuffer.CopyTo,
        /// which is not available on this platform).
        /// </summary>
        private static async Task<string> ReadHttpContentAsString(IHttpContent content)
        {
            using (var stream = await content.ReadAsInputStreamAsync())
            {
                var parts = new List<byte>();
                var blockBuffer = new Windows.Storage.Streams.Buffer(64 * 1024);
                const int maxBytes = 20 * 1024 * 1024; // 20 MB safety cap
                while (parts.Count < maxBytes)
                {
                    var read = await stream.ReadAsync(blockBuffer, 64 * 1024, Windows.Storage.Streams.InputStreamOptions.None);
                    if (read.Length == 0)
                    {
                        break;
                    }

                    var reader = Windows.Storage.Streams.DataReader.FromBuffer(read);
                    var block = new byte[(int)read.Length];
                    reader.ReadBytes(block);
                    parts.AddRange(block);
                }

                return System.Text.Encoding.UTF8.GetString(parts.ToArray());
            }
        }

        private static string ReadStringOrNull(JsonObject json, string name)
        {
            if (json.TryGetValue(name, out var value) && value.ValueType == JsonValueType.String)
            {
                return value.GetString();
            }

            return null;
        }
    }
}
