using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.SnugTV.Services;

/// <summary>An error with an HTTP status and a message people can read.</summary>
public class SnugError : Exception
{
    public SnugError(int status, string message)
        : base(message)
    {
        Status = status;
    }

    public int Status { get; }
}

public class House
{
    public string Login { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Email { get; set; }

    public string Password { get; set; } = string.Empty;

    public List<string> Members { get; set; } = new();

    /// <summary>Profiles the house made itself (deleted with the house).</summary>
    public List<string> Created { get; set; } = new();

    public string? Owner { get; set; }
}

public class HouseSession
{
    public string Token { get; set; } = string.Empty;

    public string Login { get; set; } = string.Empty;

    public string Device { get; set; } = string.Empty;

    public string Created { get; set; } = string.Empty;
}

public class Link
{
    public string Id { get; set; } = string.Empty;

    public string Token { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public long Expires { get; set; }

    public string Created { get; set; } = string.Empty;

    public string? Name { get; set; }

    public string? Email { get; set; }

    public string? Login { get; set; }

    public string? NewEmail { get; set; }
}

public class Challenge
{
    public string Id { get; set; } = string.Empty;

    public string Login { get; set; } = string.Empty;

    public string Device { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public int Tries { get; set; }

    public long Expires { get; set; }
}

public class Db
{
    public List<House> Houses { get; set; } = new();

    public List<HouseSession> Sessions { get; set; } = new();

    public List<Link> Links { get; set; } = new();

    public List<Challenge> Challenges { get; set; } = new();

    /// <summary>Movie and show libraries house profiles have been given, so a library added later reaches them too.</summary>
    public List<string>? KnownLibraries { get; set; }

    /// <summary>Name shown in the apps, by Jellyfin user id (Jellyfin names must be unique server-wide).</summary>
    public Dictionary<string, string> Names { get; set; } = new();

    /// <summary>Kids profiles: user id to birthday (yyyy-MM-dd).</summary>
    public Dictionary<string, string> Kids { get; set; } = new();

    /// <summary>Genres picked for Home, by user id.</summary>
    public Dictionary<string, List<string>> Genres { get; set; } = new();
}

/// <summary>houses.json in the plugin's data folder. One lock for everything: it's tiny.</summary>
public class Store
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();

    private static string Dir => Plugin.Instance!.DataDir;

    private static string File => Path.Combine(Dir, "houses.json");

    public T Read<T>(Func<Db, T> f)
    {
        lock (_lock)
        {
            return f(Load());
        }
    }

    /// <summary>Change and save in one go.</summary>
    public T Write<T>(Func<Db, T> f)
    {
        lock (_lock)
        {
            var db = Load();
            var r = f(db);
            Save(db);
            return r;
        }
    }

    public void Write(Action<Db> f) => Write<bool>(db =>
    {
        f(db);
        return true;
    });

    private static Db Load()
    {
        Db db;
        try
        {
            db = System.IO.File.Exists(File) ? JsonSerializer.Deserialize<Db>(System.IO.File.ReadAllText(File), Json) ?? new Db() : new Db();
        }
        catch (JsonException)
        {
            db = new Db();
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Links.RemoveAll(l => l.Expires < now);
        db.Challenges.RemoveAll(c => c.Expires < now);
        return db;
    }

    private static void Save(Db db)
    {
        Directory.CreateDirectory(Dir);
        var tmp = File + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(db, Json));
        if (!OperatingSystem.IsWindows())
        {
            System.IO.File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        System.IO.File.Move(tmp, File, true);
    }
}

public static class Crypto
{
    public static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    public static string Token(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Hex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private const int Iterations = 210_000;

    public static string HashPassword(string pw)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(pw, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2:{Iterations}:{Convert.ToHexString(salt)}:{Convert.ToHexString(key)}";
    }

    public static bool CheckPassword(string pw, string stored)
    {
        var p = stored.Split(':');
        if (p.Length != 4 || p[0] != "pbkdf2" || !int.TryParse(p[1], out var it))
        {
            return false;
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(pw, Convert.FromHexString(p[2]), it, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(key, Convert.FromHexString(p[3]));
    }

    public static bool Same(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public static string Digits(int n) => string.Concat(Enumerable.Range(0, n).Select(_ => RandomNumberGenerator.GetInt32(10)));
}

/// <summary>Wrong-password limits: per address and per house, 15 minutes.</summary>
public class Throttle
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, (int Count, DateTime Since)> _fails = new();

    public bool Over(string key, int max)
    {
        lock (_fails)
        {
            return _fails.TryGetValue(key, out var f) && f.Count >= max && DateTime.UtcNow - f.Since < Window;
        }
    }

    public void Check(string ip, string login)
    {
        if (Over("ip:" + ip, 8) || Over("house:" + login, 20))
        {
            throw new SnugError(429, "Too many tries. Wait 15 minutes and try again.");
        }
    }

    public void Failed(string key)
    {
        lock (_fails)
        {
            if (!_fails.TryGetValue(key, out var f) || DateTime.UtcNow - f.Since > Window)
            {
                _fails[key] = (1, DateTime.UtcNow);
            }
            else
            {
                _fails[key] = (f.Count + 1, f.Since);
            }
        }
    }

    public void Clear(string key)
    {
        lock (_fails)
        {
            _fails.Remove(key);
        }
    }
}
