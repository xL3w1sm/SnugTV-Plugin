using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SnugTV.Configuration;

namespace Jellyfin.Plugin.SnugTV.Services;

public record Profile(string UserId, string UserName, string? ImageTag, bool Owner, bool Admin, bool Kid, int? Age, string? Birthday, List<string> Genres);

/// <summary>
/// Houses: one sign-in per household with its people (Jellyfin users) inside. Picking a person
/// gets a normal Jellyfin token for them through Quick Connect, approved by the server, so nobody's
/// Jellyfin password is ever typed or stored. The server admin invites households by email; they
/// pick the password and add their people. Houses with an email get a 6-digit code on new devices.
/// </summary>
public partial class Houses
{
    private const long Min = 60_000;
    private readonly Store _store;
    private readonly Jf _jf;
    private readonly Mail _mail;
    private readonly Throttle _throttle = new();
    private readonly ConcurrentDictionary<string, Pair> _pairs = new();

    public Houses(Store store, Jf jf, Mail mail)
    {
        _store = store;
        _jf = jf;
        _mail = mail;
    }

    private static PluginConfiguration C => Plugin.Instance!.Configuration;

    public int MaxProfiles => Math.Clamp(C.MaxProfiles, 1, 12);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Clean(string? s, int max = 100) => new string((s ?? string.Empty).Where(c => c is not ('"' or '\r' or '\n')).Take(max).ToArray());

    public bool Enabled => _store.Read(db => db.Houses.Count > 0);

    public bool MailOn => _mail.Enabled;

    public string Brand => _mail.Brand;

    // ---- who's who ---------------------------------------------------------------------

    public House HouseFor(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            throw new SnugError(401, "Not signed in to a house");
        }

        var t = Crypto.Sha(token);
        return _store.Read(db =>
        {
            var s = db.Sessions.FirstOrDefault(x => x.Token == t);
            return (s is null ? null : db.Houses.FirstOrDefault(h => h.Login == s.Login)) ?? throw new SnugError(401, "Signed out of this house");
        });
    }

    public string ShownName(string id, string jfName) => _store.Read(db => db.Names.GetValueOrDefault(id)) ?? jfName;

    private string? OwnerOf(House h, List<JfUser> users)
    {
        if (h.Owner is not null && h.Members.Contains(h.Owner))
        {
            return h.Owner;
        }

        return h.Members.FirstOrDefault(id => users.FirstOrDefault(u => u.Id == id)?.Admin == true) ?? h.Members.FirstOrDefault();
    }

    public List<Profile> ProfilesOf(House h)
    {
        var users = _jf.All();
        var owner = OwnerOf(h, users);
        var (names, kids, genres) = _store.Read(db => (db.Names, db.Kids, db.Genres));
        return h.Members
            .Select(id => users.FirstOrDefault(u => u.Id == id))
            .Where(u => u is not null && !u.Disabled)
            .Select(u =>
            {
                var kid = kids.GetValueOrDefault(u!.Id);
                return new Profile(u.Id, names.GetValueOrDefault(u.Id) ?? u.Name, u.ImageTag, u.Id == owner, u.Admin, kid is not null, kid is null ? null : AgeOf(kid), kid, genres.GetValueOrDefault(u.Id) ?? new List<string>());
            })
            .ToList();
    }

    private static object HouseView(House h) => new { name = h.Name, login = h.Email ?? h.Login };

    public object ProfilesView(House h) => new { house = HouseView(h), profiles = ProfilesOf(h), maxProfiles = MaxProfiles };

    public object Profiles(string? token) => ProfilesView(HouseFor(token));

    private object SignedIn(string token, House h) => new { houseToken = token, house = HouseView(h), profiles = ProfilesOf(h) };

    private static string NewSession(Db db, House h, string? device)
    {
        var token = Crypto.Token();
        db.Sessions.Add(new HouseSession { Token = Crypto.Sha(token), Login = h.Login, Device = Clean(device ?? "Unknown device"), Created = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) });
        return token;
    }

    private static House? Find(Db db, string who)
    {
        var key = who.Trim().ToLowerInvariant();
        return db.Houses.FirstOrDefault(x => (x.Email is not null && x.Email == key) || x.Login == key);
    }

    public static string MaskEmail(string? e)
    {
        var parts = (e ?? string.Empty).Split('@');
        if (parts.Length != 2)
        {
            return string.Empty;
        }

        var user = parts[0];
        return user[..Math.Min(2, user.Length)] + new string('•', Math.Clamp(user.Length - 2, 1, 6)) + "@" + parts[1];
    }

    // ---- kids ----------------------------------------------------------------------------

    private static int AgeOf(string birthday)
    {
        var b = DateTime.ParseExact(birthday, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var now = DateTime.UtcNow;
        var age = now.Year - b.Year;
        if (now.Month < b.Month || (now.Month == b.Month && now.Day < b.Day))
        {
            age--;
        }

        return Math.Max(0, age);
    }

    private static string CheckBirthday(string? v)
    {
        var s = (v ?? string.Empty).Trim();
        if (!DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            throw new SnugError(400, "Pick their birthday");
        }

        if (d > DateTime.UtcNow || AgeOf(s) > 17)
        {
            throw new SnugError(400, "Kids profiles are for under-18s");
        }

        return s;
    }

    public bool IsKid(string userId) => _store.Read(db => db.Kids.ContainsKey(userId));

    /// <summary>They get a year older: keep the cap in step (when they open their profile).</summary>
    private async Task RefreshKid(string id)
    {
        var b = _store.Read(db => db.Kids.GetValueOrDefault(id));
        if (b is not null)
        {
            try
            {
                await _jf.ApplyKid(id, AgeOf(b)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    // ---- signing in ------------------------------------------------------------------------

    public async Task<object> Login(JsonNode? body, string ip)
    {
        var login = (Str(body, "username") ?? string.Empty).Trim().ToLowerInvariant();
        _throttle.Check(ip, login);
        var h = _store.Read(db => Find(db, login));
        if (h is null || !Crypto.CheckPassword(Str(body, "password") ?? string.Empty, h.Password))
        {
            _throttle.Failed("ip:" + ip);
            _throttle.Failed("house:" + login);
            throw new SnugError(401, "Wrong email or password");
        }

        _throttle.Clear("ip:" + ip);
        var device = Clean(Str(body, "deviceName") ?? "Unknown device");
        if (h.Email is not null && _mail.Enabled)
        {
            var code = Crypto.Digits(6);
            var id = Crypto.Token(18);
            _store.Write(db =>
            {
                db.Challenges.RemoveAll(c => c.Login == h.Login && c.Device == device);
                db.Challenges.Add(new Challenge { Id = Crypto.Sha(id), Login = h.Login, Device = device, Code = Crypto.Sha(code), Expires = Now + (10 * Min) });
            });
            await _mail.Send(h.Email, $"{code} is your {_mail.Brand} sign-in code", _mail.Code(code, device)).ConfigureAwait(false);
            return new { needsCode = true, challenge = id, email = MaskEmail(h.Email) };
        }

        var token = _store.Write(db => NewSession(db, h, device));
        return SignedIn(token, h);
    }

    public object Verify(JsonNode? body, string ip)
    {
        var cid = Crypto.Sha(Str(body, "challenge") ?? string.Empty);
        var c = _store.Read(db => db.Challenges.FirstOrDefault(x => x.Id == cid)) ?? throw new SnugError(410, "That code ran out. Sign in again for a new one.");
        _throttle.Check(ip, c.Login);
        var code = new string((Str(body, "code") ?? string.Empty).Where(char.IsDigit).ToArray());
        if (!Crypto.Same(Crypto.Sha(code), c.Code))
        {
            _throttle.Failed("ip:" + ip);
            var tries = _store.Write(db =>
            {
                var x = db.Challenges.FirstOrDefault(y => y.Id == cid);
                if (x is null)
                {
                    return 5;
                }

                x.Tries++;
                if (x.Tries >= 5)
                {
                    db.Challenges.Remove(x);
                }

                return x.Tries;
            });
            throw new SnugError(401, tries >= 5 ? "Too many wrong codes. Sign in again for a new one." : "Wrong code. Check the email and try again.");
        }

        return _store.Write<object>(db =>
        {
            db.Challenges.RemoveAll(x => x.Id == cid);
            var h = db.Houses.FirstOrDefault(x => x.Login == c.Login) ?? throw new SnugError(401, "That house is gone");
            var token = NewSession(db, h, c.Device);
            return (token, h);
        }) is (string t, House hh) ? SignedIn(t, hh) : throw new SnugError(500, "Server error");
    }

    public async Task<object> Enter(string? token, JsonNode? body)
    {
        var h = HouseFor(token);
        var userId = Str(body, "userId") ?? string.Empty;
        if (!h.Members.Contains(userId))
        {
            throw new SnugError(403, "That profile isn't in this house");
        }

        await RefreshKid(userId).ConfigureAwait(false);
        var d = body?["device"];
        var (accessToken, u) = await _jf.Enter(userId, Clean(Str(d, "client") ?? "SnugTV"), Clean(Str(d, "name") ?? "Phone"), Clean(Str(d, "id") ?? Crypto.Hex(8)), Clean(Str(d, "version") ?? "1.0")).ConfigureAwait(false);
        var dto = _jf.Dto(u);
        return new { AccessToken = accessToken, User = new { Id = Jf.N(u.Id), Name = ShownName(Jf.N(u.Id), u.Username), PrimaryImageTag = dto.PrimaryImageTag } };
    }

    public object Logout(string? token)
    {
        var t = Crypto.Sha(token ?? string.Empty);
        _store.Write(db => db.Sessions.RemoveAll(x => x.Token == t));
        return new { ok = true };
    }

    // ---- adding a device with a code (TV, another phone) -----------------------------------

    private sealed class Pair
    {
        public string Code { get; set; } = string.Empty;

        public string Device { get; set; } = string.Empty;

        public string Ip { get; set; } = string.Empty;

        public long Expires { get; set; }

        public object? Result { get; set; }
    }

    private const string PairLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private void SweepPairs()
    {
        foreach (var (k, p) in _pairs)
        {
            if (p.Expires < Now)
            {
                _pairs.TryRemove(k, out _);
            }
        }
    }

    private static string PairCode(string? s) => new string((s ?? string.Empty).ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    private Pair? PairByCode(string? code)
    {
        SweepPairs();
        var c = PairCode(code);
        return _pairs.Values.FirstOrDefault(p => p.Code == c && p.Result is null);
    }

    public object PairStart(JsonNode? body, string ip)
    {
        if (!Enabled)
        {
            throw new SnugError(404, "This server has no houses");
        }

        SweepPairs();
        if (_pairs.Values.Count(p => p.Ip == ip) >= 10)
        {
            throw new SnugError(429, "Too many codes. Wait a few minutes.");
        }

        string code;
        do
        {
            code = string.Concat(Enumerable.Range(0, 6).Select(_ => PairLetters[System.Security.Cryptography.RandomNumberGenerator.GetInt32(PairLetters.Length)]));
        }
        while (PairByCode(code) is not null);

        var secret = Crypto.Token(24);
        _pairs[Crypto.Sha(secret)] = new Pair { Code = code, Device = Clean(Str(body, "deviceName") ?? "A device"), Ip = ip, Expires = Now + (10 * Min) };
        return new { code, secret, expiresIn = 600 };
    }

    public object PairPoll(string? secret)
    {
        SweepPairs();
        var key = Crypto.Sha(secret ?? string.Empty);
        if (!_pairs.TryGetValue(key, out var p))
        {
            throw new SnugError(410, "That code ran out. Here is a new one.");
        }

        if (p.Result is null)
        {
            return new { pending = true };
        }

        _pairs.TryRemove(key, out _);
        return p.Result;
    }

    public object PairInfo(string? token, string? code)
    {
        var h = HouseFor(token);
        var p = PairByCode(code) ?? throw new SnugError(410, "That code has run out or was already used. Show a new one on the other device.");
        return new { device = p.Device, house = h.Name };
    }

    public object PairApprove(string? token, JsonNode? body)
    {
        var h = HouseFor(token);
        var p = PairByCode(Str(body, "code")) ?? throw new SnugError(410, "That code has run out or was already used. Show a new one on the other device.");
        var t = _store.Write(db => NewSession(db, db.Houses.First(x => x.Login == h.Login), p.Device));
        p.Result = SignedIn(t, h);
        return new { ok = true, device = p.Device, house = h.Name };
    }

    // ---- people in a house ------------------------------------------------------------------

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} .'_-]{0,29}$")]
    private static partial Regex NameRe();

    [GeneratedRegex(@"^[^\s@<>""]{1,64}@[^\s@<>""]{1,190}\.[a-z]{2,}$", RegexOptions.IgnoreCase)]
    private static partial Regex EmailRe();

    private static string CheckName(string? n)
    {
        var name = Regex.Replace((n ?? string.Empty).Trim(), @"\s+", " ");
        if (!NameRe().IsMatch(name))
        {
            throw new SnugError(400, "Names can be 1 to 30 letters, numbers, spaces, dots or dashes");
        }

        return name;
    }

    private static string CheckEmail(string? e)
    {
        var email = (e ?? string.Empty).Trim().ToLowerInvariant();
        if (!EmailRe().IsMatch(email))
        {
            throw new SnugError(400, "That email address doesn't look right");
        }

        return email;
    }

    private static string CheckNewPassword(string? pw)
    {
        if (pw is null || pw.Length < 6)
        {
            throw new SnugError(400, "Use at least 6 characters for the password");
        }

        if (pw.Length > 200)
        {
            throw new SnugError(400, "That password is too long");
        }

        return pw;
    }

    private static void Member(House h, string id)
    {
        if (!h.Members.Contains(id))
        {
            throw new SnugError(404, "That profile isn't in this house");
        }
    }

    private void NameInHouse(House h, string name, string? exceptId = null)
    {
        var same = ProfilesOf(h).FirstOrDefault(p => p.UserId != exceptId && string.Equals(p.UserName, name, StringComparison.OrdinalIgnoreCase));
        if (same is not null)
        {
            throw new SnugError(409, $"Someone in this house is already called \"{same.UserName}\"");
        }
    }

    private async Task<string> MakeProfile(string name)
    {
        var id = await _jf.CreateProfile(name).ConfigureAwait(false);
        _store.Write(db => db.Names[id] = name);
        return id;
    }

    public async Task<object> AddProfile(string? token, JsonNode? body)
    {
        var h0 = HouseFor(token);
        var name = CheckName(Str(body, "name"));
        var birthday = Bool(body, "kid") ? CheckBirthday(Str(body, "birthday")) : null;
        if (h0.Members.Count >= MaxProfiles)
        {
            throw new SnugError(400, $"A house can have up to {MaxProfiles} people");
        }

        NameInHouse(h0, name);
        var id = await MakeProfile(name).ConfigureAwait(false);
        if (birthday is not null)
        {
            try
            {
                await _jf.ApplyKid(id, AgeOf(birthday)).ConfigureAwait(false);
            }
            catch
            {
                await _jf.Delete(id).ConfigureAwait(false);
                throw;
            }
        }

        _store.Write(db =>
        {
            var h = db.Houses.First(x => x.Login == h0.Login);
            h.Members.Add(id);
            h.Created.Add(id);
            if (birthday is not null)
            {
                db.Kids[id] = birthday;
            }
        });
        return Profiles(token);
    }

    public async Task<object> RenameProfile(string? token, string id, JsonNode? body)
    {
        var h = HouseFor(token);
        Member(h, id);
        var name = CheckName(Str(body, "name"));
        NameInHouse(h, name, id);
        if (h.Created.Contains(id))
        {
            await _jf.Rename(id, name).ConfigureAwait(false);
        }

        _store.Write(db => db.Names[id] = name);
        return Profiles(token);
    }

    public async Task<object> RemoveProfile(string? token, string id, JsonNode? body)
    {
        var h0 = HouseFor(token);
        Member(h0, id);
        if (_jf.All().FirstOrDefault(u => u.Id == id)?.Admin == true)
        {
            throw new SnugError(403, "The admin profile can't be removed");
        }

        if (!Crypto.CheckPassword(Str(body, "password") ?? string.Empty, h0.Password))
        {
            throw new SnugError(403, "Wrong house password");
        }

        var made = h0.Created.Contains(id);
        if (made)
        {
            await _jf.Delete(id).ConfigureAwait(false);
        }

        _store.Write(db =>
        {
            var h = db.Houses.First(x => x.Login == h0.Login);
            h.Members.Remove(id);
            h.Created.Remove(id);
            if (h.Owner == id)
            {
                h.Owner = null;
            }

            if (made)
            {
                db.Kids.Remove(id);
                db.Names.Remove(id);
                db.Genres.Remove(id);
            }
        });
        return Profiles(token);
    }

    public async Task<object> SetKid(string? token, string id, JsonNode? body)
    {
        var h = HouseFor(token);
        Member(h, id);
        if (!Crypto.CheckPassword(Str(body, "password") ?? string.Empty, h.Password))
        {
            throw new SnugError(403, "Wrong house password");
        }

        if (_jf.All().FirstOrDefault(u => u.Id == id)?.Admin == true)
        {
            throw new SnugError(403, "The admin profile can't be a kids profile");
        }

        var birthday = Bool(body, "kid") ? CheckBirthday(Str(body, "birthday")) : null;
        await _jf.ApplyKid(id, birthday is null ? null : AgeOf(birthday)).ConfigureAwait(false);
        _store.Write(db =>
        {
            if (birthday is null)
            {
                db.Kids.Remove(id);
            }
            else
            {
                db.Kids[id] = birthday;
            }
        });
        return Profiles(token);
    }

    public async Task<object> SetAvatar(string? token, string id, JsonNode? body)
    {
        var h = HouseFor(token);
        Member(h, id);
        await _jf.SetPicture(id, Avatars.File(Str(body, "avatar"))).ConfigureAwait(false);
        return Profiles(token);
    }

    public object GenreList(string? token)
    {
        HouseFor(token);
        return new { genres = _jf.Genres() };
    }

    public object SetGenres(string? token, string id, JsonNode? body)
    {
        var h = HouseFor(token);
        Member(h, id);
        var list = (body?["genres"] as JsonArray)?.Select(g => (g?.GetValue<string>() ?? string.Empty).Trim()).Where(g => g.Length > 0).Select(g => g.Length > 40 ? g[..40] : g).Distinct().Take(12).ToList() ?? new List<string>();
        _store.Write(db =>
        {
            if (list.Count > 0)
            {
                db.Genres[id] = list;
            }
            else
            {
                db.Genres.Remove(id);
            }
        });
        return Profiles(token);
    }

    /// <summary>Anyone signed in can change their own shown name.</summary>
    public async Task<object> RenameMe(string userId, JsonNode? body)
    {
        var name = CheckName(Str(body, "name"));
        foreach (var h in _store.Read(db => db.Houses.Where(x => x.Members.Contains(userId)).ToList()))
        {
            NameInHouse(h, name, userId);
        }

        if (_store.Read(db => db.Houses.Any(x => x.Created.Contains(userId))))
        {
            await _jf.Rename(userId, name).ConfigureAwait(false);
        }

        _store.Write(db => db.Names[userId] = name);
        return new { ok = true, name };
    }

    // ---- managing your own house (the owner) -------------------------------------------

    private void RequireOwner(House h, string? callerId)
    {
        if (callerId is null || callerId != OwnerOf(h, _jf.All()))
        {
            throw new SnugError(403, "Only the house owner can do this");
        }
    }

    public object Manage(string? token, string? callerId)
    {
        var h = HouseFor(token);
        RequireOwner(h, callerId);
        return new
        {
            house = new { name = h.Name, login = h.Email ?? h.Login, email = h.Email is null ? null : MaskEmail(h.Email) },
            profiles = ProfilesOf(h).Select(p => new { p.UserId, p.UserName, p.ImageTag, p.Owner, p.Admin, p.Kid, p.Age, p.Birthday, editable = !p.Admin }),
            maxProfiles = MaxProfiles,
            mail = _mail.Enabled,
        };
    }

    private string PageUrl(string baseUrl, string page, string t) => $"{baseUrl}/SnugTV/page/{page}?t={Uri.EscapeDataString(t)}";

    public async Task<object> ChangeEmail(string? token, string? callerId, JsonNode? body, string baseUrl)
    {
        var h = HouseFor(token);
        RequireOwner(h, callerId);
        if (!Crypto.CheckPassword(Str(body, "password") ?? string.Empty, h.Password))
        {
            throw new SnugError(403, "Wrong house password");
        }

        var email = CheckEmail(Str(body, "email"));
        if (!_mail.Enabled)
        {
            throw new SnugError(503, "Email isn't set up on the server yet");
        }

        var t = _store.Write(db =>
        {
            db.Links.RemoveAll(l => l.Kind == "email" && l.Login == h.Login);
            return NewLink(db, "email", 24 * 60 * Min, l =>
            {
                l.Login = h.Login;
                l.NewEmail = email;
            });
        });
        await _mail.Send(email, $"Confirm your new {_mail.Brand} email", _mail.ConfirmEmail(PageUrl(baseUrl, "email", t))).ConfigureAwait(false);
        return new { ok = true, sentTo = MaskEmail(email) };
    }

    public object ChangePassword(string? token, string? callerId, JsonNode? body)
    {
        var h = HouseFor(token);
        RequireOwner(h, callerId);
        if (!Crypto.CheckPassword(Str(body, "current") ?? string.Empty, h.Password))
        {
            throw new SnugError(403, "Current password is wrong");
        }

        var pw = Crypto.HashPassword(CheckNewPassword(Str(body, "password")));
        var mine = Crypto.Sha(token!);
        _store.Write(db =>
        {
            db.Houses.First(x => x.Login == h.Login).Password = pw;
            db.Sessions.RemoveAll(s => s.Login == h.Login && s.Token != mine);
        });
        return new { ok = true };
    }

    // ---- emailed links: invite, email change, reset ----------------------------------

    private static string NewLink(Db db, string kind, long ttl, Action<Link> fill)
    {
        var t = Crypto.Token(24);
        var l = new Link { Id = Crypto.Hex(6), Token = Crypto.Sha(t), Kind = kind, Expires = Now + ttl, Created = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) };
        fill(l);
        db.Links.Add(l);
        return t;
    }

    private static Link LinkFor(Db db, string? t, string kind) =>
        db.Links.FirstOrDefault(x => x.Token == Crypto.Sha(t ?? string.Empty) && x.Kind == kind) ?? throw new SnugError(410, "This link has already been used or has run out. Ask for a new one.");

    public object LinkInfo(string? t) => _store.Read<object>(db =>
    {
        var l = db.Links.FirstOrDefault(x => x.Token == Crypto.Sha(t ?? string.Empty)) ?? throw new SnugError(410, "This link has already been used or has run out. Ask for a new one.");
        return l.Kind switch
        {
            "invite" => new { kind = "invite", name = l.Name, email = l.Email, maxProfiles = MaxProfiles },
            "email" => new { kind = "email", email = l.NewEmail },
            _ => new { kind = "reset", house = db.Houses.FirstOrDefault(h => h.Login == l.Login)?.Name ?? string.Empty },
        };
    });

    private static string FreeLogin(Db db, string email)
    {
        var b = Regex.Replace(email.Split('@')[0].ToLowerInvariant(), "[^a-z0-9._-]", string.Empty).TrimStart('.', '_', '-');
        b = (b.Length == 0 ? "house" : b.Length > 24 ? b[..24] : b).PadRight(2, '0');
        var login = b;
        for (var n = 2; db.Houses.Any(x => x.Login == login); n++)
        {
            login = b + n.ToString(CultureInfo.InvariantCulture);
        }

        return login;
    }

    public async Task<object> Setup(JsonNode? body)
    {
        var t = Str(body, "t");
        var l = _store.Read(db => LinkFor(db, t, "invite"));
        if (_store.Read(db => db.Houses.Any(x => x.Email == l.Email)))
        {
            throw new SnugError(409, "A house already uses that email");
        }

        var pw = Crypto.HashPassword(CheckNewPassword(Str(body, "password")));
        var names = ((body?["profiles"] as JsonArray) ?? new JsonArray()).Select(n => CheckName(n?.GetValue<string>())).ToList();
        var dupe = names.Where((n, i) => names.FindIndex(m => string.Equals(m, n, StringComparison.OrdinalIgnoreCase)) != i).FirstOrDefault();
        if (dupe is not null)
        {
            throw new SnugError(409, $"Two people are called \"{dupe}\". Give one of them a surname or initial.");
        }

        if (names.Count == 0)
        {
            throw new SnugError(400, "Add at least one person");
        }

        if (names.Count > MaxProfiles)
        {
            throw new SnugError(400, $"A house can have up to {MaxProfiles} people");
        }

        var made = new List<string>();
        try
        {
            foreach (var n in names)
            {
                made.Add(await MakeProfile(n).ConfigureAwait(false));
            }
        }
        catch
        {
            foreach (var id in made)
            {
                await _jf.Delete(id).ConfigureAwait(false);
            }

            throw;
        }

        var (token, house) = _store.Write(db =>
        {
            var h = new House { Login = FreeLogin(db, l.Email!), Name = l.Name ?? "Home", Email = l.Email, Password = pw, Members = made.ToList(), Created = made.ToList(), Owner = made[0] };
            db.Houses.Add(h);
            db.Links.RemoveAll(x => x.Token == l.Token);
            return (NewSession(db, h, Str(body, "deviceName") ?? "Web browser"), h);
        });
        return SignedIn(token, house);
    }

    public async Task<object> ConfirmEmail(JsonNode? body)
    {
        var (old, now) = _store.Write(db =>
        {
            var l = LinkFor(db, Str(body, "t"), "email");
            var h = db.Houses.FirstOrDefault(x => x.Login == l.Login) ?? throw new SnugError(410, "That house is gone");
            if (db.Houses.Any(x => x != h && x.Email == l.NewEmail))
            {
                throw new SnugError(409, "Another house already uses that email");
            }

            var o = h.Email;
            h.Email = l.NewEmail;
            db.Links.Remove(l);
            return (o, h.Email);
        });
        if (old is not null && old != now)
        {
            try
            {
                await _mail.Send(old, $"Your {_mail.Brand} email was changed", _mail.EmailChanged(MaskEmail(now))).ConfigureAwait(false);
            }
            catch (SnugError)
            {
            }
        }

        return new { ok = true };
    }

    public async Task<object> Forgot(JsonNode? body, string ip, string baseUrl)
    {
        if (_throttle.Over("forgot:" + ip, 5))
        {
            throw new SnugError(429, "Too many tries. Wait 15 minutes and try again.");
        }

        _throttle.Failed("forgot:" + ip);
        var h = _store.Read(db => Find(db, Str(body, "username") ?? string.Empty));
        if (h?.Email is not null && _mail.Enabled)
        {
            var t = _store.Write(db =>
            {
                db.Links.RemoveAll(l => l.Kind == "reset" && l.Login == h.Login);
                return NewLink(db, "reset", 60 * Min, l => l.Login = h.Login);
            });
            try
            {
                await _mail.Send(h.Email, $"Reset your {_mail.Brand} house password", _mail.Reset(PageUrl(baseUrl, "reset", t))).ConfigureAwait(false);
            }
            catch (SnugError)
            {
            }
        }

        return new { ok = true };
    }

    public object Reset(JsonNode? body)
    {
        var pw = Crypto.HashPassword(CheckNewPassword(Str(body, "password")));
        return _store.Write<object>(db =>
        {
            var l = LinkFor(db, Str(body, "t"), "reset");
            var h = db.Houses.FirstOrDefault(x => x.Login == l.Login) ?? throw new SnugError(410, "That house is gone");
            h.Password = pw;
            db.Sessions.RemoveAll(s => s.Login == h.Login);
            db.Links.Remove(l);
            return new { ok = true, login = h.Email ?? h.Login };
        });
    }

    // ---- the server admin: invites and the list of houses -------------------------------

    private static string SessionId(HouseSession s) => s.Token[..16];

    public object AdminList() => _store.Read(db =>
    {
        var users = _jf.All();
        return (object)new
        {
            users = users.Select(u => new { u.Id, u.Name, u.ImageTag, u.Disabled, u.Admin }),
            houses = db.Houses.Select(h => new
            {
                login = h.Login,
                name = h.Name,
                members = h.Members,
                people = h.Members.Select(id => db.Names.GetValueOrDefault(id) ?? users.FirstOrDefault(u => u.Id == id)?.Name ?? "?"),
                email = h.Email,
                selfRun = h.Created.Count > 0 || h.Email is not null,
                devices = db.Sessions.Where(s => s.Login == h.Login).Select(s => new { id = SessionId(s), device = s.Device, created = s.Created }),
            }),
            invites = db.Links.Where(l => l.Kind == "invite").Select(l => new { l.Id, l.Name, l.Email, l.Created, expires = DateTimeOffset.FromUnixTimeMilliseconds(l.Expires).ToString("o", CultureInfo.InvariantCulture) }),
            mail = _mail.Enabled,
            quickConnect = _jf.QuickConnectOn,
            maxProfiles = MaxProfiles,
        };
    });

    /// <summary>The admin's own house, made from existing Jellyfin users (no email needed).</summary>
    public object AdminCreate(JsonNode? body)
    {
        var name = Clean(Str(body, "name"), 60).Trim();
        if (name.Length == 0)
        {
            throw new SnugError(400, "Give the house a name");
        }

        var members = CheckMembers(body?["members"]);
        var pw = Crypto.HashPassword(CheckNewPassword(Str(body, "password")));
        var email = string.IsNullOrWhiteSpace(Str(body, "email")) ? null : CheckEmail(Str(body, "email"));
        var login = (Str(body, "login") ?? string.Empty).Trim().ToLowerInvariant();
        return _store.Write<object>(db =>
        {
            if (email is not null && db.Houses.Any(h => h.Email == email))
            {
                throw new SnugError(409, "A house already uses that email");
            }

            if (login.Length == 0)
            {
                login = email is not null ? FreeLogin(db, email) : FreeLogin(db, name + "@x");
            }
            else if (!Regex.IsMatch(login, "^[a-z0-9][a-z0-9._-]{1,31}$"))
            {
                throw new SnugError(400, "The sign-in name can only use letters, numbers, dots, dashes and underscores (2 to 32)");
            }
            else if (db.Houses.Any(x => x.Login == login))
            {
                throw new SnugError(409, $"There is already a house called \"{login}\"");
            }

            db.Houses.Add(new House { Login = login, Name = name, Email = email, Password = pw, Members = members });
            return new { ok = true, login = email ?? login };
        });
    }

    private List<string> CheckMembers(JsonNode? list)
    {
        if (list is not JsonArray a)
        {
            throw new SnugError(400, "Pick who is in the house");
        }

        var users = _jf.All();
        var ids = a.Select(x => x?.GetValue<string>() ?? string.Empty).Distinct().ToList();
        if (ids.Any(id => users.All(u => u.Id != id)))
        {
            throw new SnugError(400, "One of those people is not a Jellyfin user");
        }

        if (ids.Count > MaxProfiles)
        {
            throw new SnugError(400, $"A house can have up to {MaxProfiles} people");
        }

        return ids;
    }

    public object AdminUpdate(string login, JsonNode? body)
    {
        var members = body?["members"] is null ? null : CheckMembers(body["members"]);
        var pw = string.IsNullOrEmpty(Str(body, "password")) ? null : Crypto.HashPassword(CheckNewPassword(Str(body, "password")));
        var hasEmail = body is JsonObject o && o.ContainsKey("email");
        var email = hasEmail && !string.IsNullOrWhiteSpace(Str(body, "email")) ? CheckEmail(Str(body, "email")) : null;
        _store.Write(db =>
        {
            var h = db.Houses.FirstOrDefault(x => x.Login == login) ?? throw new SnugError(404, "No such house");
            if (Str(body, "name") is { } n)
            {
                n = Clean(n, 60).Trim();
                h.Name = n.Length > 0 ? n : throw new SnugError(400, "Give the house a name");
            }

            if (members is not null)
            {
                h.Members = members;
            }

            if (hasEmail)
            {
                if (email is not null && db.Houses.Any(x => x != h && x.Email == email))
                {
                    throw new SnugError(409, "Another house already uses that email");
                }

                h.Email = email;
            }

            if (pw is not null)
            {
                h.Password = pw;
                db.Sessions.RemoveAll(s => s.Login == login);
            }
        });
        return new { ok = true };
    }

    public async Task<object> AdminRemove(string login)
    {
        var h = _store.Read(db => db.Houses.FirstOrDefault(x => x.Login == login)) ?? throw new SnugError(404, "No such house");
        foreach (var id in h.Created)
        {
            try
            {
                await _jf.Delete(id).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _store.Write(db =>
        {
            db.Houses.RemoveAll(x => x.Login == login);
            db.Sessions.RemoveAll(s => s.Login == login);
            foreach (var id in h.Created)
            {
                db.Names.Remove(id);
                db.Kids.Remove(id);
                db.Genres.Remove(id);
            }
        });
        return new { ok = true };
    }

    public object AdminSignout(string login, JsonNode? body)
    {
        var one = Str(body, "device");
        _store.Write(db =>
        {
            if (db.Houses.All(x => x.Login != login))
            {
                throw new SnugError(404, "No such house");
            }

            db.Sessions.RemoveAll(s => s.Login == login && (one is null || SessionId(s) == one));
        });
        return new { ok = true };
    }

    public async Task<object> AdminInvite(JsonNode? body, string baseUrl)
    {
        var name = Clean(Str(body, "name"), 60).Trim();
        if (name.Length == 0)
        {
            throw new SnugError(400, "Give the house a name");
        }

        var email = CheckEmail(Str(body, "email"));
        var t = _store.Write(db =>
        {
            if (db.Houses.Any(h => h.Email == email || h.Login == email))
            {
                throw new SnugError(409, "A house already uses that email");
            }

            db.Links.RemoveAll(l => l.Kind == "invite" && l.Email == email);
            return NewLink(db, "invite", 7 * 24 * 60 * Min, l =>
            {
                l.Name = name;
                l.Email = email;
            });
        });
        var link = PageUrl(baseUrl, "setup", t);
        var emailed = false;
        if (_mail.Enabled)
        {
            await _mail.Send(email, $"{name}: your {_mail.Brand} house is ready to set up", _mail.Invite(name, link)).ConfigureAwait(false);
            emailed = true;
        }

        return new { ok = true, emailed, link };
    }

    public object AdminCancelInvite(string id)
    {
        _store.Write(db => db.Links.RemoveAll(l => l.Kind == "invite" && l.Id == id));
        return new { ok = true };
    }

    // ---- helpers -------------------------------------------------------------------------

    public static string? Str(JsonNode? n, string key)
    {
        try
        {
            return n?[key]?.GetValue<string>();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool Bool(JsonNode? n, string key)
    {
        try
        {
            return n?[key]?.GetValue<bool>() ?? false;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>The ready-made profile pictures, built into the plugin.</summary>
public static class Avatars
{
    private static readonly string Prefix = typeof(Avatars).Namespace!.Replace(".Services", ".Avatars.", StringComparison.Ordinal);

    public static List<string> Names() => typeof(Avatars).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".png", StringComparison.Ordinal))
        .Select(n => n[Prefix.Length..^4])
        .OrderBy(n => n, StringComparer.Ordinal)
        .ToList();

    public static byte[] File(string? name)
    {
        if (name is null || !Regex.IsMatch(name, "^[a-z0-9-]+$"))
        {
            throw new SnugError(404, "Not found");
        }

        using var s = typeof(Avatars).Assembly.GetManifestResourceStream(Prefix + name + ".png") ?? throw new SnugError(404, "Not found");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
