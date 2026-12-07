using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SnugTV.Configuration;

namespace Jellyfin.Plugin.SnugTV.Services;

/// <summary>
/// The Get button, through Seerr. Each viewer acts as their own Seerr user (imported from
/// Jellyfin the first time), so Seerr's own permissions and quotas still apply.
/// </summary>
public class Requests
{
    private readonly Catalog _c;
    private JsonArray? _users;
    private DateTime _usersAt;
    private (object? Route, DateTime At) _fourK;

    public Requests(Catalog c)
    {
        _c = c;
    }

    private static PluginConfiguration C => Plugin.Instance!.Configuration;

    private static string Norm(string? id) => (id ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static int? Int(JsonNode? n, string key)
    {
        try
        {
            return n?[key]?.GetValueKind() == JsonValueKind.Number ? n[key]!.GetValue<int>() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Str(JsonNode? n, string key)
    {
        try
        {
            return n?[key]?.GetValueKind() == JsonValueKind.String ? n[key]!.GetValue<string>() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<JsonArray> Users(bool force)
    {
        if (force || _users is null || DateTime.UtcNow - _usersAt > TimeSpan.FromMinutes(10))
        {
            _users = (await _c.Seerr("/user?take=1000").ConfigureAwait(false))?["results"] as JsonArray ?? new JsonArray();
            _usersAt = DateTime.UtcNow;
        }

        return _users;
    }

    public async Task<int> SeerrUserFor(User u)
    {
        var id = Jf.N(u.Id);
        int? Find(JsonArray list) => list.FirstOrDefault(x => Norm(Str(x, "jellyfinUserId")) == id) is { } m ? Int(m, "id") : null;
        if (Find(await Users(false).ConfigureAwait(false)) is { } a)
        {
            return a;
        }

        if (Find(await Users(true).ConfigureAwait(false)) is { } b)
        {
            return b;
        }

        await _c.Seerr("/user/import-from-jellyfin", HttpMethod.Post, new { jellyfinUserIds = new[] { id } }).ConfigureAwait(false);
        return Find(await Users(true).ConfigureAwait(false)) ?? throw new SnugError(502, "Could not set you up in Seerr");
    }

    /// <summary>"Get it in 4K": a separate 4K Radarr in Seerr, or a named 4K profile on the normal one.</summary>
    public async Task<object?> FourKRoute()
    {
        if (DateTime.UtcNow - _fourK.At < TimeSpan.FromMinutes(5))
        {
            return _fourK.Route;
        }

        object? route = null;
        try
        {
            var servers = (await _c.Seerr("/settings/radarr").ConfigureAwait(false)) as JsonArray ?? new JsonArray();
            if (servers.Any(r => r?["is4k"]?.GetValue<bool>() == true))
            {
                route = new { kind = "server" };
            }
            else if (C.FourKProfile.Trim().Length > 0)
            {
                var main = servers.FirstOrDefault(r => r?["isDefault"]?.GetValue<bool>() == true) ?? servers.FirstOrDefault();
                if (main is not null)
                {
                    var svc = await _c.Seerr($"/service/radarr/{Int(main, "id")}").ConfigureAwait(false);
                    var prof = (svc?["profiles"] as JsonArray)?.FirstOrDefault(p => string.Equals(Str(p, "name"), C.FourKProfile.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (prof is not null)
                    {
                        route = new FourK(Int(main, "id") ?? 0, Int(prof, "id") ?? 0, Str(main, "activeDirectory"));
                    }
                }
            }
        }
        catch (SnugError)
        {
        }

        _fourK = (route, DateTime.UtcNow);
        return route;
    }

    private sealed record FourK(int ServerId, int ProfileId, string? RootFolder);

    /// <summary>Request status: 1 pending approval, 2 approved, 3 declined, 4 failed, 5 completed.</summary>
    private static string RequestState(JsonNode rq)
    {
        var s = Int(rq, "status");
        var m = Int(rq["media"], "status");
        return s switch
        {
            3 => "declined",
            4 => "failed",
            1 => "pending",
            _ => m switch
            {
                5 => "available",
                4 => "partial",
                7 when s == 5 => "removed",
                _ => "downloading",
            },
        };
    }

    private static bool Cancellable(JsonNode rq) => Int(rq, "status") == 1 || (Int(rq, "status") == 2 && Int(rq["media"], "status") is not (4 or 5));

    public async Task<object> Make(int me, JsonNode? body)
    {
        var type = Houses.Str(body, "type") switch { "tv" => "tv", "movie" => "movie", _ => throw new SnugError(400, "Bad request") };
        var tmdbId = Int(body, "tmdbId") ?? 0;
        if (tmdbId <= 0)
        {
            throw new SnugError(400, "Bad request");
        }

        var payload = new Dictionary<string, object> { ["mediaType"] = type, ["mediaId"] = tmdbId };
        if (type == "tv")
        {
            payload["seasons"] = "all";
        }

        JsonNode? rq;
        if (Houses.Bool(body, "fourK") && type == "movie")
        {
            var route = await FourKRoute().ConfigureAwait(false) ?? throw new SnugError(400, "4K isn't set up on the server");
            payload["userId"] = me;
            if (route is FourK f)
            {
                payload["serverId"] = f.ServerId;
                payload["profileId"] = f.ProfileId;
                if (f.RootFolder is not null)
                {
                    payload["rootFolder"] = f.RootFolder;
                }
            }
            else
            {
                payload["is4k"] = true;
            }

            rq = await _c.Seerr("/request", HttpMethod.Post, payload).ConfigureAwait(false);
        }
        else
        {
            rq = await _c.Seerr("/request", HttpMethod.Post, payload, me).ConfigureAwait(false);
        }

        _c.Forget("discover");
        return new { id = Int(rq, "id"), state = rq is null ? "pending" : RequestState(rq) };
    }

    public async Task<object> RequestCollection(int id, int me, JsonNode? body)
    {
        var c = (Dictionary<string, object?>)await _c.GetCollection(id, me).ConfigureAwait(false);
        _c.Forget($"c:{id}");
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var pick = (body?["tmdbIds"] as JsonArray)?.Select(x => x?.GetValue<int>() ?? 0).ToHashSet();
        var done = new List<string>();
        var failed = new List<string>();
        foreach (var p in (List<Dictionary<string, object?>>)c["parts"]!)
        {
            var released = p["released"] as string;
            if ((string)p["state"]! != "none" || released is null || string.CompareOrdinal(released, today) > 0 || (pick is not null && !pick.Contains((int)p["tmdbId"]!)))
            {
                continue;
            }

            try
            {
                await _c.Seerr("/request", HttpMethod.Post, new { mediaType = "movie", mediaId = (int)p["tmdbId"]! }, me).ConfigureAwait(false);
                done.Add((string)p["title"]!);
            }
            catch (SnugError e)
            {
                failed.Add($"{p["title"]} ({e.Message})");
            }
        }

        _c.Forget($"c:{id}");
        return new { requested = done, failed };
    }

    public async Task<object> Mine(int me)
    {
        var data = await _c.Seerr($"/request?take=60&skip=0&filter=all&sort=added&requestedBy={me}", asUser: me).ConfigureAwait(false);
        var list = (data?["results"] as JsonArray ?? new JsonArray()).Where(rq => rq is not null && Int(rq["requestedBy"], "id") == me && RequestState(rq) != "removed").Select(rq => rq!).ToList();
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var results = await Task.WhenAll(list.Select(async rq =>
        {
            var type = Str(rq, "type") == "tv" || Str(rq["media"], "mediaType") == "tv" ? "tv" : "movie";
            var tmdbId = Int(rq["media"], "tmdbId") ?? 0;
            Dictionary<string, object?>? d = null;
            try
            {
                d = (Dictionary<string, object?>)await _c.Info(type, tmdbId).ConfigureAwait(false);
            }
            catch (SnugError)
            {
            }

            var (homeDate, isOut) = await _c.HomeRelease(type, tmdbId).ConfigureAwait(false);

            return new Dictionary<string, object?>
            {
                ["id"] = Int(rq, "id"),
                ["type"] = type,
                ["tmdbId"] = tmdbId,
                ["title"] = d?["title"] ?? $"TMDB #{tmdbId}",
                ["year"] = d?["year"],
                ["poster"] = d?["poster"],
                ["state"] = RequestState(rq),
                ["requestedAt"] = Str(rq, "createdAt"),
                ["jellyfinId"] = Str(rq["media"], "jellyfinMediaId"),
                ["canCancel"] = Cancellable(rq),
                ["download"] = Catalog.DownloadInfo(rq["media"]),
                ["homeDate"] = homeDate,
                ["out"] = isOut,
                ["waiting4k"] = false,
                ["why"] = null,
            };
        })).ConfigureAwait(false);
        return new { results };
    }

    public async Task<object> Cancel(int me, int id)
    {
        var rq = await _c.Seerr($"/request/{id}", asUser: me).ConfigureAwait(false) ?? throw new SnugError(404, "Not found");
        if (Int(rq["requestedBy"], "id") != me)
        {
            throw new SnugError(403, "Not your request");
        }

        if (!Cancellable(rq))
        {
            throw new SnugError(409, "It's already here, too late to cancel");
        }

        if (Int(rq, "status") == 1)
        {
            await _c.Seerr($"/request/{id}", HttpMethod.Delete, asUser: me).ConfigureAwait(false);
        }
        else
        {
            // Already approved, so Radarr/Sonarr are looking for it. Drop the request, and if
            // nobody else asked for it, take it out of Radarr/Sonarr too so the search stops.
            var type = Str(rq, "type") == "tv" || Str(rq["media"], "mediaType") == "tv" ? "tv" : "movie";
            var mediaId = Int(rq["media"], "id");
            JsonNode? fresh = null;
            try
            {
                fresh = await _c.Seerr($"/{type}/{Int(rq["media"], "tmdbId")}").ConfigureAwait(false);
            }
            catch (SnugError)
            {
            }

            var others = (fresh?["mediaInfo"]?["requests"] as JsonArray ?? new JsonArray()).Count(r => Int(r, "id") != id && Int(r, "status") != 3);
            await _c.Seerr($"/request/{id}", HttpMethod.Delete).ConfigureAwait(false);
            if (mediaId is { } mid && others == 0)
            {
                var is4k = rq["is4k"]?.GetValue<bool>() == true;
                try
                {
                    await _c.Seerr($"/media/{mid}/file{(is4k ? "?is4k=true" : string.Empty)}", HttpMethod.Delete).ConfigureAwait(false);
                    await _c.Seerr($"/media/{mid}", HttpMethod.Delete).ConfigureAwait(false);
                }
                catch (SnugError)
                {
                }
            }

            _c.Forget($"d:{type}:{Int(rq["media"], "tmdbId")}");
        }

        _c.Forget("discover");
        return new { ok = true };
    }
}
