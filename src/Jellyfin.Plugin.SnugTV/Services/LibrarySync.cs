using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SnugTV.Services;

/// <summary>
/// House profiles only see the libraries they were given when they were made.
/// Every few minutes this gives every profile the plugin made any movie or show
/// library that has been added since, so a new library shows up for the whole
/// house without the admin editing each hidden user. It never removes access.
/// </summary>
public sealed class LibrarySync : IHostedService, IDisposable
{
    private readonly Store _store;
    private readonly Jf _jf;
    private readonly ILogger<LibrarySync> _log;
    private Timer? _timer;
    private int _running;

    public LibrarySync(Store store, Jf jf, ILogger<LibrarySync> log)
    {
        _store = store;
        _jf = jf;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = Run(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    public async Task Run()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            return;
        }

        try
        {
            var current = _jf.LibraryIds();
            var currentIds = current.Select(Jf.N).ToList();
            // First run: everything counts as new, so profiles made before this version catch up.
            var known = _store.Read(db => db.KnownLibraries?.ToHashSet()) ?? new HashSet<string>();
            var fresh = current.Where(g => !known.Contains(Jf.N(g))).ToArray();
            if (fresh.Length > 0)
            {
                var profiles = _store.Read(db => db.Houses.SelectMany(h => h.Created).Distinct().ToList());
                foreach (var id in profiles)
                {
                    await _jf.AddLibraries(id, fresh).ConfigureAwait(false);
                }

                _log.LogInformation("SnugTV: gave {Count} house profiles {Libraries} new libraries", profiles.Count, fresh.Length);
            }

            _store.Write(db => { db.KnownLibraries = currentIds; });
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "SnugTV: library sync failed");
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }
}
