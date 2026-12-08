using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.QuickConnect;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SnugTV.Services;

public record JfUser(string Id, string Name, string? ImageTag, bool Disabled, bool Admin);

/// <summary>Everything the plugin does to Jellyfin itself: users, policies, pictures, sign-ins.</summary>
public class Jf
{
    private readonly IUserManager _users;
    private readonly IQuickConnect _qc;
    private readonly IAuthorizationContext _auth;
    private readonly ILibraryManager _library;
    private readonly IServerConfigurationManager _config;

    public Jf(IUserManager users, IQuickConnect qc, IAuthorizationContext auth, ILibraryManager library, IServerConfigurationManager config)
    {
        _users = users;
        _qc = qc;
        _auth = auth;
        _library = library;
        _config = config;
    }

    public static string N(Guid id) => id.ToString("N");

    public bool QuickConnectOn => _qc.IsEnabled;

    public UserDto Dto(User u) => _users.GetUserDto(u, null);

    public List<JfUser> All() => _users.GetUsers().Select(u =>
    {
        var d = Dto(u);
        return new JfUser(N(u.Id), u.Username, d.PrimaryImageTag, d.Policy?.IsDisabled ?? false, d.Policy?.IsAdministrator ?? false);
    }).ToList();

    public User? Get(string id) => Guid.TryParse(id, out var g) ? _users.GetUserById(g) : null;

    public User Must(string id) => Get(id) ?? throw new SnugError(404, "That person isn't on this server any more");

    /// <summary>Who is calling, from their Jellyfin token (null when nobody).</summary>
    public async Task<User?> Caller(HttpRequest req)
    {
        try
        {
            var info = await _auth.GetAuthorizationInfo(req).ConfigureAwait(false);
            return info.IsAuthenticated && info.User is not null && !info.IsApiKey ? info.User : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<User> MustCaller(HttpRequest req) => await Caller(req).ConfigureAwait(false) ?? throw new SnugError(401, "Not signed in");

    public bool IsAdmin(User u) => Dto(u).Policy?.IsAdministrator ?? false;

    /// <summary>The Movies and Shows libraries, which house profiles get.</summary>
    public Guid[] LibraryIds() => _library.GetVirtualFolders()
        .Where(f => f.CollectionType == CollectionTypeOptions.movies || f.CollectionType == CollectionTypeOptions.tvshows)
        .Select(f => Guid.Parse(f.ItemId))
        .ToArray();

    public string FreeName(string name, string? exceptId = null)
    {
        var taken = All().Where(u => u.Id != exceptId).Select(u => u.Name.ToLowerInvariant()).ToHashSet();
        var n = name;
        for (var i = 2; taken.Contains(n.ToLowerInvariant()); i++)
        {
            n = $"{name} {i}";
        }

        return n;
    }

    /// <summary>A new Jellyfin user for a house: never admin, hidden, Movies and Shows only, random password nobody knows.</summary>
    public async Task<string> CreateProfile(string name)
    {
        var u = await _users.CreateUserAsync(FreeName(name)).ConfigureAwait(false);
        try
        {
            await _users.ChangePassword(u.Id, Crypto.Token(24)).ConfigureAwait(false);
            var p = Dto(_users.GetUserById(u.Id)!).Policy ?? new UserPolicy();
            p.IsAdministrator = false;
            p.IsHidden = true;
            p.IsDisabled = false;
            p.EnableAllFolders = false;
            p.EnabledFolders = LibraryIds();
            p.EnableContentDeletion = false;
            p.EnableContentDeletionFromFolders = Array.Empty<string>();
            p.EnableCollectionManagement = false;
            p.EnableSubtitleManagement = false;
            p.EnableLiveTvManagement = false;
            p.EnableLiveTvAccess = false;
            p.EnableRemoteControlOfOtherUsers = false;
            p.EnableSharedDeviceControl = false;
            p.EnablePublicSharing = false;
            p.EnableMediaPlayback = true;
            p.EnableContentDownloading = true;
            p.EnableRemoteAccess = true;
            await _users.UpdatePolicyAsync(u.Id, p).ConfigureAwait(false);
        }
        catch
        {
            await _users.DeleteUserAsync(u.Id).ConfigureAwait(false);
            throw;
        }

        return N(u.Id);
    }

    /// <summary>Gives a house profile libraries it doesn't have yet. Never takes any away.</summary>
    public async Task AddLibraries(string id, IReadOnlyCollection<Guid> libraries)
    {
        if (Get(id) is not { } u)
        {
            return;
        }

        var p = Dto(u).Policy;
        if (p is null || p.EnableAllFolders || p.IsAdministrator)
        {
            return;
        }

        var have = p.EnabledFolders ?? Array.Empty<Guid>();
        var missing = libraries.Where(l => !have.Contains(l)).ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        p.EnabledFolders = have.Concat(missing).ToArray();
        await _users.UpdatePolicyAsync(u.Id, p).ConfigureAwait(false);
    }

    public async Task Delete(string id)
    {
        if (Get(id) is { } u)
        {
            await _users.DeleteUserAsync(u.Id).ConfigureAwait(false);
        }
    }

    public async Task Rename(string id, string name)
    {
        var u = Must(id);
        var want = FreeName(name, id);
        if (u.Username != want)
        {
            await _users.RenameUser(u.Id, u.Username, want).ConfigureAwait(false);
        }
    }

    /// <summary>Jellyfin's rating scores line up with ages (12A = 12, PG-13 = 13, R = 17), so the cap is their age.</summary>
    public async Task ApplyKid(string id, int? age)
    {
        var u = Must(id);
        var p = Dto(u).Policy ?? new UserPolicy();
        p.MaxParentalRating = age is null ? null : Math.Min(age.Value, 17);
        p.BlockUnratedItems = age is null ? Array.Empty<UnratedItem>() : new[] { UnratedItem.Movie, UnratedItem.Series, UnratedItem.Trailer, UnratedItem.Other };
        await _users.UpdatePolicyAsync(u.Id, p).ConfigureAwait(false);
    }

    public async Task SetPicture(string id, byte[] png)
    {
        var u = Must(id);
        if (u.ProfileImage is not null)
        {
            try
            {
                File.Delete(u.ProfileImage.Path);
            }
            catch (IOException)
            {
            }

            await _users.ClearProfileImageAsync(u).ConfigureAwait(false);
            u = Must(id);
        }

        var dir = Path.Combine(_config.ApplicationPaths.UserConfigurationDirectoryPath, u.Username);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"profile-{Crypto.Hex(4)}.png");
        await File.WriteAllBytesAsync(path, png).ConfigureAwait(false);
        u.ProfileImage = new Jellyfin.Database.Implementations.Entities.ImageInfo(path);
        await _users.UpdateUserAsync(u).ConfigureAwait(false);
    }

    /// <summary>Sign someone in without their password, through Quick Connect approved by the server itself.</summary>
    public async Task<(string Token, User User)> Enter(string id, string client, string device, string deviceId, string version)
    {
        if (!_qc.IsEnabled)
        {
            throw new SnugError(503, "Turn on Quick Connect in the Jellyfin dashboard (General settings) so houses can sign people in");
        }

        var u = Must(id);
        var info = new AuthorizationInfo { Client = client, Device = device, DeviceId = deviceId, Version = version };
        var start = _qc.TryConnect(info);
        if (!await _qc.AuthorizeRequest(u.Id, start.Code).ConfigureAwait(false))
        {
            throw new SnugError(502, "Jellyfin wouldn't sign that profile in");
        }

        var r = _qc.GetAuthorizedRequest(start.Secret);
        return (r.AccessToken, u);
    }

    public List<string> Genres()
    {
        var q = new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }, Recursive = true };
        return _library.GetGenres(q).Items.Select(x => x.Item.Name).Where(n => !string.IsNullOrEmpty(n)).OrderBy(n => n).ToList();
    }

    /// <summary>The library item for a TMDB id, if we have it.</summary>
    public string? ItemByTmdb(string type, int tmdbId)
    {
        var q = new InternalItemsQuery
        {
            IncludeItemTypes = new[] { type == "tv" ? BaseItemKind.Series : BaseItemKind.Movie },
            Recursive = true,
            HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            Limit = 1,
        };
        var item = _library.GetItemList(q).FirstOrDefault();
        return item is null ? null : N(item.Id);
    }

    /// <summary>Films this person can see that have a TMDB id (kids limits apply).</summary>
    public List<(string ItemId, int Tmdb)> UserFilms(User u)
    {
        var q = new InternalItemsQuery(u) { IncludeItemTypes = new[] { BaseItemKind.Movie }, Recursive = true };
        return _library.GetItemList(q)
            .Select(i => (N(i.Id), i.ProviderIds.TryGetValue("Tmdb", out var t) && int.TryParse(t, out var n) ? n : 0))
            .Where(x => x.Item2 > 0)
            .ToList();
    }

    /// <summary>Every TMDB id in the library (films and shows), for marking "here" on big lists.</summary>
    public Dictionary<string, string> TmdbIndex()
    {
        var q = new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }, Recursive = true };
        var d = new Dictionary<string, string>();
        foreach (var i in _library.GetItemList(q))
        {
            if (i.ProviderIds.TryGetValue("Tmdb", out var t) && !string.IsNullOrEmpty(t))
            {
                d[(i is MediaBrowser.Controller.Entities.TV.Series ? "tv:" : "movie:") + t] = N(i.Id);
            }
        }

        return d;
    }
}
