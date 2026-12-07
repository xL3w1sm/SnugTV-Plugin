using System.Net.Mime;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SnugTV.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SnugTV.Api;

/// <summary>
/// Everything the SnugTV apps ask the plugin for, under /SnugTV. Calls carry either the
/// person's Jellyfin token (normal Jellyfin auth header) or a house token (X-House-Token).
/// </summary>
[ApiController]
[Route("SnugTV")]
[AllowAnonymous]
public class SnugController : ControllerBase
{
    private readonly Houses _houses;
    private readonly Catalog _catalog;
    private readonly Requests _requests;
    private readonly Jf _jf;
    private readonly ILogger<SnugController> _log;

    public SnugController(Houses houses, Catalog catalog, Requests requests, Jf jf, ILogger<SnugController> log)
    {
        _houses = houses;
        _catalog = catalog;
        _requests = requests;
        _jf = jf;
        _log = log;
    }

    private string? HouseToken => Request.Headers["X-House-Token"].FirstOrDefault();

    private string Ip => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>Where links in emails point: the admin's public address, or the one this call came in on.</summary>
    private string BaseUrl
    {
        get
        {
            var set = Plugin.Instance!.Configuration.PublicUrl.Trim().TrimEnd('/');
            return set.Length > 0 ? set : $"{Request.Scheme}://{Request.Host}{Request.PathBase}".TrimEnd('/');
        }
    }

    private static readonly JsonSerializerOptions Out = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private async Task<ActionResult> Run(Func<Task<object>> f)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            return new JsonResult(await f().ConfigureAwait(false), Out);
        }
        catch (SnugError e)
        {
            return new JsonResult(new { error = e.Message }, Out) { StatusCode = e.Status };
        }
        catch (Exception e)
        {
            _log.LogError(e, "SnugTV {Path}", Request.Path);
            return new JsonResult(new { error = "Server error" }, Out) { StatusCode = 500 };
        }
    }

    private Task<ActionResult> Run(Func<object> f) => Run(() => Task.FromResult(f()));

    private async Task<JsonNode?> Body()
    {
        if (Request.ContentLength is > 20_000)
        {
            throw new SnugError(413, "Too big");
        }

        try
        {
            return await JsonNode.ParseAsync(Request.Body).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<User> Admin()
    {
        var u = await _jf.MustCaller(Request).ConfigureAwait(false);
        return _jf.IsAdmin(u) ? u : throw new SnugError(403, "Only the server admin can manage houses");
    }

    private static readonly Regex IdRe = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

    private static string Id(string id)
    {
        var n = id.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        return IdRe.IsMatch(n) ? n : throw new SnugError(404, "Not found");
    }

    // ---- what this server can do -------------------------------------------------------

    [HttpGet("health")]
    public Task<ActionResult> Health() => Run(async () => new
    {
        ok = true,
        plugin = Plugin.Instance!.Version.ToString(),
        configured = Catalog.SeerrOn,
        fourK = Catalog.SeerrOn && await _requests.FourKRoute().ConfigureAwait(false) is not null,
        catalog = Catalog.BrowseOn,
        houses = _houses.Enabled,
        mail = _houses.MailOn,
        quickConnect = _jf.QuickConnectOn,
        brand = _houses.Brand,
        named = !string.IsNullOrWhiteSpace(Plugin.Instance!.Configuration.Brand),
    });

    /// <summary>The admin renames the server in the app: every app and email uses the new name.</summary>
    [HttpPost("admin/brand")]
    public async Task<ActionResult> SetBrand()
    {
        var b = await Body();
        return await Run(async () =>
        {
            await Admin();
            var name = (b?["name"]?.GetValue<string>() ?? string.Empty).Trim();
            if (name.Length > 24) { name = name[..24]; }
            Plugin.Instance!.Configuration.Brand = name;
            Plugin.Instance.SaveConfiguration();
            return new { ok = true, brand = _houses.Brand };
        });
    }

    [HttpGet("avatars")]
    public Task<ActionResult> AvatarList() => Run(() => new { avatars = Avatars.Names() });

    [HttpGet("avatars/{name}.png")]
    public ActionResult Avatar(string name)
    {
        try
        {
            Response.Headers.CacheControl = "public, max-age=86400";
            return File(Avatars.File(name), "image/png");
        }
        catch (SnugError)
        {
            return NotFound();
        }
    }

    // ---- houses ------------------------------------------------------------------------

    [HttpPost("house/login")]
    public async Task<ActionResult> HouseLogin() { var b = await Body(); return await Run(() => _houses.Login(b, Ip)); }

    [HttpPost("house/verify")]
    public async Task<ActionResult> HouseVerify() { var b = await Body(); return await Run(() => _houses.Verify(b, Ip)); }

    [HttpGet("house/profiles")]
    public Task<ActionResult> HouseProfiles() => Run(() => _houses.Profiles(HouseToken));

    [HttpPost("house/enter")]
    public async Task<ActionResult> HouseEnter() { var b = await Body(); return await Run(() => _houses.Enter(HouseToken, b)); }

    [HttpPost("house/logout")]
    public Task<ActionResult> HouseLogout() => Run(() => _houses.Logout(HouseToken));

    [HttpPost("house/forgot")]
    public async Task<ActionResult> HouseForgot() { var b = await Body(); return await Run(() => _houses.Forgot(b, Ip, BaseUrl)); }

    [HttpPost("house/reset")]
    public async Task<ActionResult> HouseReset() { var b = await Body(); return await Run(() => _houses.Reset(b)); }

    [HttpGet("house/link")]
    public Task<ActionResult> HouseLink([FromQuery] string? t) => Run(() => _houses.LinkInfo(t));

    [HttpPost("house/setup")]
    public async Task<ActionResult> HouseSetup() { var b = await Body(); return await Run(() => _houses.Setup(b)); }

    [HttpPost("house/confirm-email")]
    public async Task<ActionResult> HouseConfirmEmail() { var b = await Body(); return await Run(() => _houses.ConfirmEmail(b)); }

    [HttpPost("house/pair")]
    public async Task<ActionResult> PairStart() { var b = await Body(); return await Run(() => _houses.PairStart(b, Ip)); }

    [HttpGet("house/pair")]
    public Task<ActionResult> PairPoll([FromQuery] string? secret) => Run(() => _houses.PairPoll(secret));

    [HttpGet("house/pair/info")]
    public Task<ActionResult> PairInfo([FromQuery] string? code) => Run(() => _houses.PairInfo(HouseToken, code));

    [HttpPost("house/pair/approve")]
    public async Task<ActionResult> PairApprove() { var b = await Body(); return await Run(() => _houses.PairApprove(HouseToken, b)); }

    [HttpGet("house/manage")]
    public Task<ActionResult> HouseManage() => Run(async () => _houses.Manage(HouseToken, (await _jf.Caller(Request).ConfigureAwait(false)) is { } u ? Jf.N(u.Id) : null));

    [HttpPost("house/email")]
    public async Task<ActionResult> HouseEmail() { var b = await Body(); return await Run(async () => await _houses.ChangeEmail(HouseToken, (await _jf.Caller(Request)) is { } u ? Jf.N(u.Id) : null, b, BaseUrl)); }

    [HttpPost("house/password")]
    public async Task<ActionResult> HousePassword() { var b = await Body(); return await Run(async () => _houses.ChangePassword(HouseToken, (await _jf.Caller(Request)) is { } u ? Jf.N(u.Id) : null, b)); }

    [HttpPost("house/profile")]
    public async Task<ActionResult> AddProfile() { var b = await Body(); return await Run(() => _houses.AddProfile(HouseToken, b)); }

    [HttpPut("house/profile/{id}")]
    public async Task<ActionResult> RenameProfile(string id) { var b = await Body(); return await Run(() => _houses.RenameProfile(HouseToken, Id(id), b)); }

    [HttpPost("house/profile/{id}/remove")]
    public async Task<ActionResult> RemoveProfile(string id) { var b = await Body(); return await Run(() => _houses.RemoveProfile(HouseToken, Id(id), b)); }

    [HttpPost("house/profile/{id}/kid")]
    public async Task<ActionResult> SetKid(string id) { var b = await Body(); return await Run(() => _houses.SetKid(HouseToken, Id(id), b)); }

    [HttpPost("house/profile/{id}/avatar")]
    public async Task<ActionResult> SetAvatar(string id) { var b = await Body(); return await Run(() => _houses.SetAvatar(HouseToken, Id(id), b)); }

    [HttpPost("house/profile/{id}/genres")]
    public async Task<ActionResult> SetGenres(string id) { var b = await Body(); return await Run(() => _houses.SetGenres(HouseToken, Id(id), b)); }

    [HttpGet("house/genres")]
    public Task<ActionResult> Genres() => Run(() => _houses.GenreList(HouseToken));

    // ---- your own name -------------------------------------------------------------------

    [HttpGet("me/name")]
    public Task<ActionResult> MyName() => Run(async () =>
    {
        var u = await _jf.MustCaller(Request).ConfigureAwait(false);
        return new { name = _houses.ShownName(Jf.N(u.Id), u.Username) };
    });

    [HttpPost("me/name")]
    public async Task<ActionResult> RenameMe()
    {
        var b = await Body();
        return await Run(async () => await _houses.RenameMe(Jf.N((await _jf.MustCaller(Request)).Id), b));
    }

    // ---- the server admin ----------------------------------------------------------------

    [HttpGet("admin/houses")]
    public Task<ActionResult> AdminList() => Run(async () =>
    {
        await Admin().ConfigureAwait(false);
        return _houses.AdminList();
    });

    [HttpPost("admin/houses")]
    public async Task<ActionResult> AdminCreate() { var b = await Body(); return await Run(async () => { await Admin(); return _houses.AdminCreate(b); }); }

    [HttpPut("admin/houses/{login}")]
    public async Task<ActionResult> AdminUpdate(string login) { var b = await Body(); return await Run(async () => { await Admin(); return _houses.AdminUpdate(login, b); }); }

    [HttpDelete("admin/houses/{login}")]
    public Task<ActionResult> AdminRemove(string login) => Run(async () => { await Admin(); return await _houses.AdminRemove(login); });

    [HttpPost("admin/houses/{login}/signout")]
    public async Task<ActionResult> AdminSignout(string login) { var b = await Body(); return await Run(async () => { await Admin(); return _houses.AdminSignout(login, b); }); }

    [HttpPost("admin/invites")]
    public async Task<ActionResult> AdminInvite() { var b = await Body(); return await Run(async () => { await Admin(); return await _houses.AdminInvite(b, BaseUrl); }); }

    [HttpDelete("admin/invites/{id}")]
    public Task<ActionResult> AdminCancelInvite(string id) => Run(async () => { await Admin(); return _houses.AdminCancelInvite(id); });

    // ---- films and shows we don't have: search, details, actors, Get -------------------

    private async Task<(User User, int? Seerr)> Viewer(bool needSeerr)
    {
        var u = await _jf.MustCaller(Request).ConfigureAwait(false);
        if (needSeerr && !Catalog.SeerrOn)
        {
            throw new SnugError(503, "Requests are not set up on the server");
        }

        if (!Catalog.BrowseOn)
        {
            throw new SnugError(503, "Connect Seerr or add a TMDB key in the SnugTV plugin settings");
        }

        return (u, Catalog.SeerrOn ? await _requests.SeerrUserFor(u).ConfigureAwait(false) : null);
    }

    private bool Kid(User u) => _houses.IsKid(Jf.N(u.Id));

    private static int TmdbId(string? s) => int.TryParse(s, out var n) && n > 0 ? n : throw new SnugError(400, "Bad tmdbId");

    [HttpGet("collections/owned")]
    public Task<ActionResult> Owned([FromQuery] string? all) => Run(async () =>
    {
        var u = await _jf.MustCaller(Request).ConfigureAwait(false);
        if (!Catalog.BrowseOn)
        {
            return new { collections = Array.Empty<object>() };
        }

        var list = await _catalog.OwnedCollections(_jf.UserFilms(u), Jf.N(u.Id)).ConfigureAwait(false);
        return new { collections = all == "1" ? list : list.Where(c => ((dynamic)c).itemIds.Count > 1).ToList() };
    });

    [HttpGet("search")]
    public Task<ActionResult> Search([FromQuery] string? q, [FromQuery] int? page) => Run(async () =>
    {
        var (u, me) = await Viewer(false).ConfigureAwait(false);
        if (Kid(u))
        {
            return new { results = Array.Empty<object>(), collections = Array.Empty<object>() };
        }

        return await _catalog.Search(q ?? string.Empty, Math.Max(1, page ?? 1), me).ConfigureAwait(false);
    });

    [HttpGet("titles")]
    public Task<ActionResult> Titles() => Run(async () =>
    {
        var (u, _) = await Viewer(false).ConfigureAwait(false);
        return Kid(u) ? new { titles = Array.Empty<string>() } : await _catalog.Titles().ConfigureAwait(false);
    });

    [HttpGet("discover")]
    public Task<ActionResult> Discover() => Run(async () =>
    {
        var (u, _) = await Viewer(false).ConfigureAwait(false);
        return Kid(u) ? new { results = Array.Empty<object>() } : await _catalog.Discover().ConfigureAwait(false);
    });

    [HttpGet("trailer")]
    public Task<ActionResult> Trailer([FromQuery] string? type, [FromQuery] string? tmdbId) => Run(async () =>
    {
        await Viewer(false).ConfigureAwait(false);
        return await _catalog.Trailer(type == "tv" ? "tv" : "movie", TmdbId(tmdbId)).ConfigureAwait(false);
    });

    [HttpGet("info")]
    public Task<ActionResult> Info([FromQuery] string? type, [FromQuery] string? tmdbId) => Run(async () =>
    {
        var (u, _) = await Viewer(false).ConfigureAwait(false);
        if (Kid(u))
        {
            throw new SnugError(403, "Ask a grown-up to get this for you");
        }

        return await _catalog.Info(type == "tv" ? "tv" : "movie", TmdbId(tmdbId)).ConfigureAwait(false);
    });

    [HttpGet("person")]
    public Task<ActionResult> Person([FromQuery] string? tmdbId) => Run(async () =>
    {
        await Viewer(false).ConfigureAwait(false);
        return await _catalog.Person(TmdbId(tmdbId)).ConfigureAwait(false);
    });

    [HttpGet("collection/{id:int}")]
    public Task<ActionResult> Collection(int id) => Run(async () =>
    {
        var (_, me) = await Viewer(false).ConfigureAwait(false);
        return await _catalog.GetCollection(id, me).ConfigureAwait(false);
    });

    [HttpPost("collection/{id:int}/request")]
    public async Task<ActionResult> RequestCollection(int id)
    {
        var b = await Body();
        return await Run(async () =>
        {
            var (u, me) = await Viewer(true);
            if (Kid(u))
            {
                throw new SnugError(403, "Ask a grown-up to get this for you");
            }

            return await _requests.RequestCollection(id, me!.Value, b);
        });
    }

    [HttpPost("request")]
    public async Task<ActionResult> MakeRequest()
    {
        var b = await Body();
        return await Run(async () =>
        {
            var (u, me) = await Viewer(true);
            if (Kid(u))
            {
                throw new SnugError(403, "Ask a grown-up to get this for you");
            }

            return await _requests.Make(me!.Value, b);
        });
    }

    [HttpGet("requests")]
    public Task<ActionResult> MyRequests() => Run(async () =>
    {
        var (u, me) = await Viewer(true).ConfigureAwait(false);
        return Kid(u) ? new { results = Array.Empty<object>() } : await _requests.Mine(me!.Value).ConfigureAwait(false);
    });

    [HttpDelete("request/{id:int}")]
    public Task<ActionResult> Cancel(int id) => Run(async () =>
    {
        var (_, me) = await Viewer(true).ConfigureAwait(false);
        return await _requests.Cancel(me!.Value, id).ConfigureAwait(false);
    });

    // ---- the pages behind links in emails ----------------------------------------------------

    [HttpGet("page/{name}")]
    public ActionResult Page(string name)
    {
        if (name is not ("setup" or "reset" or "email"))
        {
            return NotFound();
        }

        using var s = GetType().Assembly.GetManifestResourceStream("Jellyfin.Plugin.SnugTV.Web.house.html");
        using var r = new StreamReader(s!);
        var html = r.ReadToEnd().Replace("{{BRAND}}", System.Net.WebUtility.HtmlEncode(_houses.Brand), StringComparison.Ordinal);
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Content(html, MediaTypeNames.Text.Html);
    }
}
