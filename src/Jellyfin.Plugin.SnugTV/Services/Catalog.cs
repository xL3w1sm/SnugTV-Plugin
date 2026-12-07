using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SnugTV.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SnugTV.Services;

/// <summary>
/// Films and shows that aren't necessarily on the server: search, details, actor pages,
/// trending, collections. Comes from Seerr when it's connected (which also gives the Get
/// button), otherwise straight from TMDB with the admin's own TMDB key (browse only).
/// </summary>
public partial class Catalog
{
    private const string Img = "https://image.tmdb.org/t/p";
    private readonly IHttpClientFactory _http;
    private readonly Jf _jf;
    private readonly ILogger<Catalog> _log;
    private readonly ConcurrentDictionary<string, (object Value, DateTime Until)> _cache = new();

    public Catalog(IHttpClientFactory http, Jf jf, ILogger<Catalog> log)
    {
        _http = http;
        _jf = jf;
        _log = log;
    }

    private static PluginConfiguration C => Plugin.Instance!.Configuration;

    public static bool SeerrOn => !string.IsNullOrWhiteSpace(C.SeerrUrl) && !string.IsNullOrWhiteSpace(C.SeerrApiKey);

    public static bool TmdbOn => !string.IsNullOrWhiteSpace(C.TmdbApiKey);

    /// <summary>Search, actor pages and details for things not on the server.</summary>
    public static bool BrowseOn => SeerrOn || TmdbOn;

    public void Forget(string key) => _cache.TryRemove(key, out _);

    public void ForgetAll() => _cache.Clear();

    private async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> f)
        where T : class
    {
        if (_cache.TryGetValue(key, out var hit) && hit.Until > DateTime.UtcNow && hit.Value is T v)
        {
            return v;
        }

        var value = await f().ConfigureAwait(false);
        _cache[key] = (value, DateTime.UtcNow + ttl);
        return value;
    }

    // ---- talking to Seerr and TMDB -------------------------------------------------

    public async Task<JsonNode?> Seerr(string path, HttpMethod? method = null, object? body = null, int? asUser = null)
    {
        if (!SeerrOn)
        {
            throw new SnugError(503, "Seerr isn't connected on the server");
        }

        using var req = new HttpRequestMessage(method ?? HttpMethod.Get, C.SeerrUrl.TrimEnd('/') + "/api/v1" + path);
        req.Headers.Add("X-Api-Key", C.SeerrApiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (asUser is { } u)
        {
            req.Headers.Add("X-API-User", u.ToString(CultureInfo.InvariantCulture));
        }

        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var res = await _http.CreateClient().SendAsync(req).ConfigureAwait(false);
        var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
        JsonNode? data = null;
        try
        {
            data = string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
        }

        if (!res.IsSuccessStatusCode)
        {
            var status = (int)res.StatusCode is 401 or 403 ? 502 : (int)res.StatusCode;
            string? msg = null;
            try
            {
                msg = data?["message"]?.GetValue<string>();
            }
            catch (InvalidOperationException)
            {
            }

            throw new SnugError(status, msg ?? $"Seerr said {(int)res.StatusCode}");
        }

        return data;
    }

    private async Task<JsonNode?> Tmdb(string path)
    {
        var key = C.TmdbApiKey.Trim();
        var bearer = key.StartsWith("eyJ", StringComparison.Ordinal);
        var url = "https://api.themoviedb.org/3" + path + (bearer ? string.Empty : (path.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "api_key=" + Uri.EscapeDataString(key));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (bearer)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        using var res = await _http.CreateClient().SendAsync(req).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new SnugError((int)res.StatusCode == 401 ? 502 : (int)res.StatusCode, $"TMDB said {(int)res.StatusCode}");
        }

        return Camel(JsonNode.Parse(await res.Content.ReadAsStringAsync().ConfigureAwait(false)));
    }

    /// <summary>TMDB answers in snake_case and Seerr in camelCase: make TMDB look like Seerr.</summary>
    private static JsonNode? Camel(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                var r = new JsonObject();
                foreach (var (k, v) in o.ToList())
                {
                    var name = k switch
                    {
                        "videos" => "relatedVideos",
                        "release_dates" when v is JsonObject => "releases",
                        "belongs_to_collection" => "collection",
                        "media_type" => "mediaType",
                        // Seerr passes these through from TMDB untouched, so keep them as they are.
                        "release_dates" or "iso_3166_1" or "iso_639_1" => k,
                        _ => SnakeToCamel(k),
                    };
                    var val = Camel(v?.DeepClone());
                    // TMDB wraps videos in {results: [...]}, Seerr gives the list.
                    if (name == "relatedVideos" && val is JsonObject vo && vo["results"] is JsonArray list)
                    {
                        val = list.DeepClone();
                    }

                    r[name] = val;
                }

                return r;
            case JsonArray a:
                return new JsonArray(a.Select(x => Camel(x?.DeepClone())).ToArray());
            default:
                return n?.DeepClone();
        }
    }

    private static string SnakeToCamel(string s)
    {
        // Leave country codes like iso_3166_1 alone (Seerr keeps those as is).
        if (s.StartsWith("iso_", StringComparison.Ordinal) || !s.Contains('_', StringComparison.Ordinal))
        {
            return s;
        }

        var parts = s.Split('_');
        return parts[0] + string.Concat(parts.Skip(1).Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    // ---- small JSON helpers ----------------------------------------------------------

    private static string? Str(JsonNode? n, string key)
    {
        try
        {
            return n?[key]?.GetValueKind() == JsonValueKind.String ? n[key]!.GetValue<string>() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static double? Num(JsonNode? n, string key)
    {
        try
        {
            return n?[key]?.GetValueKind() == JsonValueKind.Number ? n[key]!.GetValue<double>() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static int? Int(JsonNode? n, string key) => Num(n, key) is { } d ? (int)d : null;

    private static IEnumerable<JsonNode> Arr(JsonNode? n, string key) =>
        n?[key] is JsonArray a ? a.Where(x => x is not null).Select(x => x!) : Enumerable.Empty<JsonNode>();

    private static string Today => DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---- shaping (same answers the MartinTV server gives) ------------------------------

    /// <summary>Seerr media status: 2 pending, 3 processing, 4 partial, 5 available, 6 blacklisted.</summary>
    private static string MediaState(JsonNode? info) => Int(info, "status") switch
    {
        5 => "available",
        4 => "partial",
        3 => "processing",
        2 => "requested",
        6 => "blocked",
        _ => "none",
    };

    public static object? DownloadInfo(JsonNode? media)
    {
        var list = Arr(media, "downloadStatus").Concat(Arr(media, "downloadStatus4k")).ToList();
        if (list.Count == 0)
        {
            return null;
        }

        var size = list.Sum(d => Num(d, "size") ?? 0);
        var left = list.Sum(d => Num(d, "sizeLeft") ?? 0);
        var times = list.Select(d => DateTime.TryParse(Str(d, "estimatedCompletionTime"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t) ? t : (DateTime?)null).Where(t => t is not null).ToList();
        var eta = times.Count > 0 ? times.Max() : null;
        var ok = eta is { } e && e > DateTime.UtcNow && e < DateTime.UtcNow.AddDays(7);
        return new { pct = size > 0 ? (int)Math.Round((size - left) / size * 100) : 0, eta = ok ? eta!.Value.ToString("o", CultureInfo.InvariantCulture) : null };
    }

    private Dictionary<string, string>? _index;
    private DateTime _indexAt;

    /// <summary>TMDB id to library item, refreshed every few minutes (TMDB-only mode).</summary>
    private Dictionary<string, string> Index()
    {
        if (_index is null || DateTime.UtcNow - _indexAt > TimeSpan.FromMinutes(5))
        {
            _index = _jf.TmdbIndex();
            _indexAt = DateTime.UtcNow;
        }

        return _index;
    }

    public Dictionary<string, object?> Shape(JsonNode r, string? typeOverride = null)
    {
        var type = typeOverride ?? (Str(r, "mediaType") == "tv" ? "tv" : "movie");
        var date = Str(r, "releaseDate") ?? Str(r, "firstAirDate") ?? string.Empty;
        var info = r["mediaInfo"];
        var tmdbId = Int(r, "id") ?? 0;
        string state;
        string? jellyfinId;
        if (info is not null || SeerrOn)
        {
            state = MediaState(info);
            jellyfinId = Str(info, "jellyfinMediaId");
        }
        else
        {
            jellyfinId = Index().GetValueOrDefault(type + ":" + tmdbId);
            state = jellyfinId is null ? "none" : "available";
        }

        var poster = Str(r, "posterPath");
        var backdrop = Str(r, "backdropPath");
        return new Dictionary<string, object?>
        {
            ["tmdbId"] = tmdbId,
            ["type"] = type,
            ["title"] = Str(r, "title") ?? Str(r, "name") ?? string.Empty,
            ["year"] = date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : null,
            ["overview"] = Str(r, "overview") ?? string.Empty,
            ["poster"] = poster is null ? null : $"{Img}/w342{poster}",
            ["backdrop"] = backdrop is null ? null : $"{Img}/w780{backdrop}",
            ["popularity"] = Num(r, "popularity") ?? 0,
            ["votes"] = Num(r, "voteCount") ?? 0,
            ["state"] = state,
            ["jellyfinId"] = jellyfinId,
            ["download"] = DownloadInfo(info),
        };
    }

    private Task<JsonNode?> Details(string type, int tmdbId) =>
        Cached<JsonNode?>($"d:{type}:{tmdbId}", TimeSpan.FromHours(6), async () =>
        {
            try
            {
                if (SeerrOn)
                {
                    return await Seerr($"/{type}/{tmdbId}").ConfigureAwait(false);
                }

                var extra = type == "tv" ? "credits,videos,content_ratings" : "credits,videos,release_dates";
                return await Tmdb($"/{type}/{tmdbId}?language=en-US&append_to_response={extra}").ConfigureAwait(false);
            }
            catch (SnugError)
            {
                return null;
            }
        })!;

    private async Task<JsonNode?> Collection(int id, int? me, bool fresh = false)
    {
        if (fresh)
        {
            Forget($"c:{id}");
        }

        return await Cached<JsonNode?>($"c:{id}", TimeSpan.FromMinutes(1), async () =>
            SeerrOn ? await Seerr($"/collection/{id}", asUser: me).ConfigureAwait(false) : await Tmdb($"/collection/{id}?language=en-US").ConfigureAwait(false)).ConfigureAwait(false);
    }

    private Dictionary<string, object?> ShapeCollection(JsonNode c)
    {
        var parts = Arr(c, "parts")
            .Select(p =>
            {
                var s = Shape(p, "movie");
                s["released"] = Str(p, "releaseDate");
                return s;
            })
            .OrderBy(p => (string?)p["released"] ?? "9999", StringComparer.Ordinal)
            .ToList();
        var poster = Str(c, "posterPath");
        var backdrop = Str(c, "backdropPath");
        return new Dictionary<string, object?>
        {
            ["id"] = Int(c, "id"),
            ["name"] = Str(c, "name"),
            ["overview"] = Str(c, "overview") ?? string.Empty,
            ["poster"] = poster is null ? null : $"{Img}/w342{poster}",
            ["backdrop"] = backdrop is null ? null : $"{Img}/w1280{backdrop}",
            ["parts"] = parts,
        };
    }

    // ---- what the apps ask for -----------------------------------------------------------

    public async Task<object> Search(string q, int page, int? me)
    {
        q = q.Trim();
        if (q.Length < 2)
        {
            return new { results = Array.Empty<object>() };
        }

        var enc = Uri.EscapeDataString(q);
        async Task<JsonNode?> Page(int p) => SeerrOn
            ? await Seerr($"/search?query={enc}&page={p}&language=en", asUser: me).ConfigureAwait(false)
            : await Tmdb($"/search/multi?query={enc}&page={p}&language=en-US").ConfigureAwait(false);
        var data = await Page(page).ConfigureAwait(false);
        JsonNode? more = null;
        if (page == 1 && (Int(data, "totalPages") ?? 1) > 1)
        {
            try
            {
                more = await Page(2).ConfigureAwait(false);
            }
            catch (SnugError)
            {
            }
        }

        var results = Arr(data, "results").Concat(Arr(more, "results")).Where(r => Str(r, "mediaType") is "movie" or "tv").ToList();
        var tops = results.Where(r => Str(r, "mediaType") == "movie").Take(6).ToList();
        var details = await Task.WhenAll(tops.Select(r => Details("movie", Int(r, "id") ?? 0))).ConfigureAwait(false);
        var colIds = details.Select(d => Int(d?["collection"], "id")).Where(i => i is not null).Select(i => i!.Value).Distinct().Take(3).ToList();
        var cols = new List<object>();
        foreach (var id in colIds)
        {
            try
            {
                var c = await Collection(id, me).ConfigureAwait(false);
                if (c is not null)
                {
                    var s = ShapeCollection(c);
                    if (((List<Dictionary<string, object?>>)s["parts"]!).Count > 1)
                    {
                        cols.Add(s);
                    }
                }
            }
            catch (SnugError)
            {
            }
        }

        var seen = new HashSet<string>();
        var shaped = results.Select(r => Shape(r))
            .Where(r => seen.Add((string)r["type"]! + r["tmdbId"]))
            .OrderByDescending(r => (double)r["votes"]!).ThenByDescending(r => (double)r["popularity"]!)
            .ToList();
        return new { page = Int(data, "page") ?? page, totalPages = Int(data, "totalPages") ?? 1, results = shaped, collections = cols };
    }

    public async Task<object> Trailer(string type, int id)
    {
        var vids = Arr(await Details(type, id).ConfigureAwait(false), "relatedVideos").Where(v => Str(v, "site") == "YouTube" && Str(v, "key") is not null).ToList();
        var best = vids.FirstOrDefault(v => Str(v, "type") == "Trailer") ?? vids.FirstOrDefault(v => Str(v, "type") == "Teaser") ?? vids.FirstOrDefault();
        return new { key = Str(best, "key") };
    }

    public async Task<object> Info(string type, int id)
    {
        var d = await Details(type, id).ConfigureAwait(false) ?? throw new SnugError(404, "Not found");
        var rel = Arr(d["releases"], "results").ToList();
        var cert = (rel.FirstOrDefault(r => Str(r, "iso_3166_1") == "GB") ?? rel.FirstOrDefault(r => Str(r, "iso_3166_1") == "US")) is { } rr
            ? Arr(rr, "release_dates").Select(x => Str(x, "certification")).FirstOrDefault(s => !string.IsNullOrEmpty(s))
            : null;
        var tvCert = Arr(d["contentRatings"], "results").FirstOrDefault(r => Str(r, "iso_3166_1") is "GB" or "US") is { } cr ? Str(cr, "rating") : null;
        var s = Shape(d, type);
        var backdrop = Str(d, "backdropPath");
        s["backdrop"] = backdrop is null ? null : $"{Img}/w1280{backdrop}";
        s["runtime"] = type == "movie" ? Int(d, "runtime") : Arr(d, "episodeRunTime").Select(x => (int?)x.GetValue<int>()).FirstOrDefault();
        s["seasons"] = type == "tv" ? Int(d, "numberOfSeasons") : null;
        s["genres"] = Arr(d, "genres").Select(g => Str(g, "name")).Where(n => n is not null).Take(3).ToList();
        s["rating"] = type == "movie" ? cert : tvCert;
        s["score"] = Num(d, "voteAverage") is { } va && va > 0 ? Math.Round(va * 10) / 10 : null;
        s["tagline"] = string.IsNullOrEmpty(Str(d, "tagline")) ? null : Str(d, "tagline");
        s["cast"] = Arr(d["credits"], "cast").Take(14).Select(c => new
        {
            tmdbId = Int(c, "id"),
            name = Str(c, "name"),
            role = string.IsNullOrEmpty(Str(c, "character")) ? null : Str(c, "character"),
            photo = Str(c, "profilePath") is { } pp ? $"{Img}/w185{pp}" : null,
        }).ToList();
        return s;
    }

    /// <summary>When it can be watched at home: a film's first digital/disc date, a show's first air date.</summary>
    public async Task<(string? HomeDate, bool? Out)> HomeRelease(string type, int id)
    {
        var d = await Details(type, id).ConfigureAwait(false);
        var today = Today;
        if (type == "tv")
        {
            var first = Str(d, "firstAirDate");
            return (string.IsNullOrEmpty(first) ? null : first, string.IsNullOrEmpty(first) ? null : string.CompareOrdinal(first, today) <= 0);
        }

        var home = Arr(d?["releases"], "results").SelectMany(c => Arr(c, "release_dates"))
            .Where(r => Int(r, "type") is 4 or 5)
            .Select(r => (Str(r, "release_date") ?? string.Empty) is { Length: >= 10 } x ? x[..10] : null)
            .Where(x => x is not null)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
        if (home.Count > 0)
        {
            return (home[0], string.CompareOrdinal(home[0], today) <= 0);
        }

        var cinema = Str(d, "releaseDate");
        if (string.IsNullOrEmpty(cinema))
        {
            return (null, null);
        }

        var fourMonthsAgo = DateTime.UtcNow.AddDays(-120).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return (null, string.CompareOrdinal(cinema, fourMonthsAgo) < 0);
    }

    [GeneratedRegex(@"\b(himself|herself|themselves|self|archive footage)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SelfRole();

    public async Task<object> Person(int id)
    {
        var credits = await Cached<JsonNode>($"p:{id}", TimeSpan.FromHours(6), async () =>
        {
            try
            {
                return (SeerrOn ? await Seerr($"/person/{id}/combined_credits?language=en").ConfigureAwait(false) : await Tmdb($"/person/{id}/combined_credits?language=en-US").ConfigureAwait(false)) ?? new JsonObject();
            }
            catch (SnugError)
            {
                return new JsonObject();
            }
        }).ConfigureAwait(false);
        var today = Today;
        var seen = new HashSet<int>();
        var results = Arr(credits, "cast")
            .Where(r => Str(r, "mediaType") == "movie" && Str(r, "posterPath") is not null && seen.Add(Int(r, "id") ?? 0))
            .Select(r =>
            {
                var s = Shape(r, "movie");
                s["released"] = string.IsNullOrEmpty(Str(r, "releaseDate")) ? null : Str(r, "releaseDate");
                s["doc"] = Arr(r, "genreIds").Any(g => g.GetValue<double>() == 99) || SelfRole().IsMatch(Str(r, "character") ?? string.Empty);
                return s;
            })
            .Where(r => (string)r["state"]! != "none" || (r["released"] is string rel && ((bool)r["doc"]! || string.CompareOrdinal(rel, today) > 0 || (double)r["votes"]! >= 50)))
            .OrderByDescending(r => (string?)r["released"] ?? "9999", StringComparer.Ordinal)
            .ToList();
        return new { results };
    }

    /// <summary>The best known titles, so search can guess what's being typed. Kept for a day.</summary>
    public async Task<object> Titles()
    {
        var titles = await Cached<List<string>>("titles", TimeSpan.FromHours(24), async () =>
        {
            var jobs = Enumerable.Range(1, 50).Select(p => ("movie", p)).Concat(Enumerable.Range(1, 20).Select(p => ("tv", p))).ToList();
            var found = new List<(string Title, double Votes)>();
            for (var i = 0; i < jobs.Count; i += 5)
            {
                var got = await Task.WhenAll(jobs.Skip(i).Take(5).Select(async j =>
                {
                    try
                    {
                        return SeerrOn
                            ? await Seerr($"/discover/{(j.Item1 == "movie" ? "movies" : "tv")}?page={j.Item2}&sortBy=vote_count.desc&language=en").ConfigureAwait(false)
                            : await Tmdb($"/discover/{j.Item1}?page={j.Item2}&sort_by=vote_count.desc&language=en-US").ConfigureAwait(false);
                    }
                    catch (SnugError)
                    {
                        return null;
                    }
                })).ConfigureAwait(false);
                foreach (var d in got)
                {
                    found.AddRange(Arr(d, "results").Select(r => (Str(r, "title") ?? Str(r, "name") ?? string.Empty, Num(r, "voteCount") ?? 0)));
                }
            }

            return found.OrderByDescending(f => f.Votes).Select(f => f.Title).Where(t => t.Length > 0).Distinct().ToList();
        }).ConfigureAwait(false);
        if (titles.Count < 200)
        {
            Forget("titles");
        }

        return new { titles };
    }

    /// <summary>Popular films and shows the server doesn't have yet.</summary>
    public async Task<object> Discover()
    {
        var pages = await Cached<JsonNode?[]>("discover", TimeSpan.FromMinutes(10), () => Task.WhenAll(new[] { 1, 2 }.Select(async p =>
        {
            try
            {
                return SeerrOn ? await Seerr($"/discover/trending?page={p}&language=en").ConfigureAwait(false) : await Tmdb($"/trending/all/week?page={p}&language=en-US").ConfigureAwait(false);
            }
            catch (SnugError)
            {
                return null;
            }
        }))).ConfigureAwait(false);
        var seen = new HashSet<string>();
        var results = pages.SelectMany(d => Arr(d, "results"))
            .Where(r => Str(r, "mediaType") is "movie" or "tv" && Str(r, "posterPath") is not null)
            .Select(r => Shape(r))
            .Where(r => (string)r["state"]! is not ("available" or "partial" or "blocked") && seen.Add((string)r["type"]! + r["tmdbId"]))
            .Take(20)
            .ToList();
        return new { results };
    }

    public async Task<object> GetCollection(int id, int? me) => ShapeCollection(await Collection(id, me).ConfigureAwait(false) ?? throw new SnugError(404, "Not found"));

    /// <summary>Films someone has two or more of from one collection (or all with ?all=1), so lists can show one card.</summary>
    public async Task<List<object>> OwnedCollections(IReadOnlyList<(string ItemId, int Tmdb)> films, string userId)
    {
        return await Cached<List<object>>($"owned:{userId}", TimeSpan.FromMinutes(10), async () =>
        {
            var byId = new Dictionary<int, (string Name, string? Poster, string? Backdrop, List<string> Items)>();
            for (var i = 0; i < films.Count; i += 8)
            {
                var part = films.Skip(i).Take(8).ToList();
                var found = await Task.WhenAll(part.Select(f => Details("movie", f.Tmdb))).ConfigureAwait(false);
                for (var n = 0; n < part.Count; n++)
                {
                    var c = found[n]?["collection"];
                    if (Int(c, "id") is not { } cid)
                    {
                        continue;
                    }

                    if (!byId.ContainsKey(cid))
                    {
                        byId[cid] = (Str(c, "name") ?? string.Empty, Str(c, "posterPath") is { } p ? $"{Img}/w500{p}" : null, Str(c, "backdropPath") is { } b ? $"{Img}/w1280{b}" : null, new List<string>());
                    }

                    byId[cid].Items.Add(part[n].ItemId);
                }
            }

            return byId.Select(kv => (object)new { id = kv.Key, name = kv.Value.Name, poster = kv.Value.Poster, backdrop = kv.Value.Backdrop, itemIds = kv.Value.Items }).ToList();
        }).ConfigureAwait(false);
    }
}
